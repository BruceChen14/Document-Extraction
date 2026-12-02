using System.Diagnostics;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocExtraction.Infrastructure.Parser;

public class PythonDocumentParserClient : IDocumentParserClient
{
    private readonly string _pythonExecutable;
    private readonly string _entryPointPath;
    private readonly int _defaultDpi;
    private readonly bool _enableOcrFallback;
    private readonly int _timeoutSeconds;
    private readonly ILogger<PythonDocumentParserClient> _logger;

    public PythonDocumentParserClient(IConfiguration configuration, ILogger<PythonDocumentParserClient> logger)
    {
        _logger = logger;
        _pythonExecutable = configuration["Parser:PythonExecutable"] ?? "python";
        var configuredEntry = configuration["Parser:EntryPoint"] ?? "./parser/parse_document.py";
        _entryPointPath = ResolveEntryPointPath(configuredEntry);
        _defaultDpi = int.TryParse(configuration["Parser:DefaultDpi"], out var dpi) ? dpi : 300;
        _enableOcrFallback = !bool.TryParse(configuration["Parser:EnableOcrFallback"], out var fb) || fb;
        _timeoutSeconds = int.TryParse(configuration["Parser:TimeoutSeconds"], out var timeout) ? timeout : 180;
    }

    public async Task<ParseDocumentResult> ParseAsync(ParseDocumentRequest request, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_entryPointPath))
        {
            return new ParseDocumentResult
            {
                Success = false,
                ErrorCode = "PARSER_NOT_FOUND",
                ErrorMessage = $"Python parser entry point not found at '{_entryPointPath}'."
            };
        }

        var psi = new ProcessStartInfo
        {
            FileName = _pythonExecutable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_entryPointPath) ?? Environment.CurrentDirectory
        };

        psi.Environment["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True";
        psi.Environment["DISABLE_MODEL_SOURCE_CHECK"] = "True";
        psi.Environment["PYTHONUTF8"] = "1";

        psi.ArgumentList.Add(_entryPointPath);
        psi.ArgumentList.Add("--input");
        psi.ArgumentList.Add(request.RawFileFullPath);
        psi.ArgumentList.Add("--output");
        psi.ArgumentList.Add(request.OutputJsonFullPath);
        psi.ArgumentList.Add("--doc-id");
        psi.ArgumentList.Add(request.DocId);
        psi.ArgumentList.Add("--target-schema");
        psi.ArgumentList.Add(request.TargetSchema);
        psi.ArgumentList.Add("--schema-version");
        psi.ArgumentList.Add(request.SchemaVersion);
        psi.ArgumentList.Add("--attachments-dir");
        psi.ArgumentList.Add(request.AttachmentsDirFullPath);
        psi.ArgumentList.Add("--dpi");
        psi.ArgumentList.Add(_defaultDpi.ToString());

        if (!string.IsNullOrWhiteSpace(request.SourceTypeHint))
        {
            psi.ArgumentList.Add("--source-type");
            psi.ArgumentList.Add(request.SourceTypeHint);
        }

        if (!_enableOcrFallback)
        {
            psi.ArgumentList.Add("--disable-ocr-fallback");
        }

        using var process = new Process { StartInfo = psi };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
            _logger.LogError("Parser timed out for docId {DocId} after {Timeout}s", request.DocId, _timeoutSeconds);
            return new ParseDocumentResult
            {
                Success = false,
                ErrorCode = "PARSER_TIMEOUT",
                ErrorMessage = $"Python parser exceeded timeout of {_timeoutSeconds} seconds."
            };
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var (errCode, errMsg) = ExtractParserError(process.ExitCode, stderr);
            _logger.LogWarning("Parser failed for docId {DocId} with exit code {ExitCode}: {Code} - {Msg}",
                request.DocId, process.ExitCode, errCode, errMsg);
            return new ParseDocumentResult
            {
                Success = false,
                ErrorCode = errCode,
                ErrorMessage = errMsg
            };
        }

        if (!File.Exists(request.OutputJsonFullPath))
        {
            return new ParseDocumentResult
            {
                Success = false,
                ErrorCode = "PARSER_OUTPUT_MISSING",
                ErrorMessage = "Parser exited 0 but did not produce representation JSON file."
            };
        }

        // Parse the generated DocumentRepresentation.json to extract metadata & attachments
        var jsonText = await File.ReadAllTextAsync(request.OutputJsonFullPath, cancellationToken);
        using var jsonDoc = JsonDocument.Parse(jsonText);
        var root = jsonDoc.RootElement;

        var result = new ParseDocumentResult
        {
            Success = true,
            EffectiveSourceType = root.TryGetProperty("source_type", out var st) ? st.GetString() : null,
            PageCount = root.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array
                ? pages.GetArrayLength()
                : 0
        };

        if (root.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array)
        {
            foreach (var w in warnings.EnumerateArray())
            {
                var s = w.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    result.Warnings.Add(s);
                }
            }
        }

        if (root.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in attachments.EnumerateArray())
            {
                result.Attachments.Add(new ExtractedAttachmentDto
                {
                    Ordinal = a.TryGetProperty("ordinal", out var ord) ? ord.GetInt32() : 0,
                    Filename = a.TryGetProperty("filename", out var fn) ? fn.GetString() ?? "attachment.bin" : "attachment.bin",
                    ContentType = a.TryGetProperty("content_type", out var ct) ? ct.GetString() ?? "application/octet-stream" : "application/octet-stream",
                    SizeBytes = a.TryGetProperty("size_bytes", out var sz) ? sz.GetInt64() : 0,
                    Sha256 = a.TryGetProperty("sha256", out var sha) ? sha.GetString() ?? "" : "",
                    IsSupported = a.TryGetProperty("is_supported", out var sup) && sup.GetBoolean(),
                    UnsupportedReason = a.TryGetProperty("unsupported_reason", out var ur) ? ur.GetString() : null,
                    SavedPath = a.TryGetProperty("saved_path", out var sp) ? sp.GetString() : null,
                    SuggestedIdempotencyKey = a.TryGetProperty("suggested_idempotency_key", out var ik) ? ik.GetString() : null
                });
            }
        }

        return result;
    }

    private static (string errorCode, string errorMessage) ExtractParserError(int exitCode, string stderr)
    {
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            // Look from last line backwards for structured JSON error emitted by CLI
            var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if (lines[i].StartsWith("{") && lines[i].EndsWith("}"))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(lines[i]);
                        var code = doc.RootElement.TryGetProperty("error_code", out var c) ? c.GetString() : null;
                        var msg = doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(code))
                        {
                            return (code, msg ?? stderr);
                        }
                    }
                    catch
                    {
                        // Ignore non-JSON stderr lines
                    }
                }
            }
        }

        var fallbackCode = exitCode switch
        {
            2 => "UNSUPPORTED_FILE_TYPE",
            3 => "FILE_CORRUPTED",
            4 => "OCR_FAILED",
            _ => "PARSER_ERROR"
        };

        return (fallbackCode, string.IsNullOrWhiteSpace(stderr) ? $"Parser exited with code {exitCode}." : stderr.Trim());
    }

    private static string ResolveEntryPointPath(string configuredPath)
    {
        if (Path.IsPathRooted(configuredPath) && File.Exists(configuredPath))
        {
            return configuredPath;
        }

        var candidates = new List<string>
        {
            Path.GetFullPath(configuredPath)
        };

        // Walk upwards from current directory and AppContext.BaseDirectory to find repo root containing parser/parse_document.py
        var searchStarts = new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory };
        foreach (var start in searchStarts)
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 10 && dir != null; i++)
            {
                candidates.Add(Path.Combine(dir.FullName, configuredPath.TrimStart('.', '/', '\\')));
                dir = dir.Parent;
            }
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.GetFullPath(configuredPath);
    }
}
