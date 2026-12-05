using System.Text;
using System.Text.RegularExpressions;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;

namespace DocExtraction.Infrastructure.Output;

/// <summary>
/// V1 default Output Adapter: writes Final JSON payload atomically to the configured export directory.
/// Uses safe filename sanitization (no path traversal) and temp-file rename so consumers never read partial JSON.
/// </summary>
public class FileOutputAdapter : IDocumentOutputAdapter
{
    private static readonly Regex UnsafeCharsRegex = new(@"[^a-zA-Z0-9_\-\.]", RegexOptions.Compiled);
    private readonly string _exportRootFullPath;

    public string AdapterName => "FILE";

    public FileOutputAdapter(OutputOptions options)
    {
        var path = string.IsNullOrWhiteSpace(options.ExportPath) ? "./data/exports" : options.ExportPath;
        _exportRootFullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(_exportRootFullPath);
    }

    public async Task<OutputResult> SendAsync(
        string dispatchKey,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dispatchKey))
        {
            return OutputResult.Fail("OUTPUT_FAILED", "DispatchKey is required.");
        }

        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return OutputResult.Fail("OUTPUT_FAILED", "PayloadJson is empty.");
        }

        try
        {
            Directory.CreateDirectory(_exportRootFullPath);

            var safeKey = UnsafeCharsRegex.Replace(dispatchKey.Trim(), "_").Trim('.');
            if (string.IsNullOrWhiteSpace(safeKey))
            {
                safeKey = $"export_{Guid.NewGuid():N}";
            }

            var targetFileName = $"{safeKey}.json";
            var fullTargetPath = Path.GetFullPath(Path.Combine(_exportRootFullPath, targetFileName));

            // Guard against path traversal (Spec Section 16)
            if (!fullTargetPath.StartsWith(_exportRootFullPath, StringComparison.OrdinalIgnoreCase))
            {
                return OutputResult.Fail("OUTPUT_FAILED", "Invalid export target path detected.");
            }

            var tempPath = $"{fullTargetPath}.tmp.{Guid.NewGuid():N}";
            try
            {
                await File.WriteAllTextAsync(tempPath, payloadJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
                File.Move(tempPath, fullTargetPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { /* ignore cleanup error */ }
                }
            }

            return OutputResult.Ok(fullTargetPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OutputResult.Fail("OUTPUT_FAILED", $"Failed to write export file: {ex.Message}");
        }
    }
}
