using System.Security.Cryptography;
using DocExtraction.Application.Interfaces;

namespace DocExtraction.Infrastructure.Storage;

public class LocalFileStorageService : IFileStorageService
{
    private readonly string _storageRoot;
    private readonly string _rawDirectory;

    public LocalFileStorageService(string? storageRoot = null)
    {
        _storageRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(storageRoot) ? "./data" : storageRoot);
        _rawDirectory = Path.Combine(_storageRoot, "raw");
        Directory.CreateDirectory(_rawDirectory);
    }

    public async Task<(string relativePath, string fullPath, string sha256)> SaveRawFileAsync(Stream stream, string originalFilename, CancellationToken cancellationToken = default)
    {
        if (stream == null || !stream.CanRead)
        {
            throw new ArgumentException("Stream is not readable.", nameof(stream));
        }

        var safeName = SanitizeFilename(originalFilename);
        var tempFile = Path.Combine(_rawDirectory, $"{Guid.NewGuid():N}.tmp");

        string sha256Hex;
        using (var sha256 = SHA256.Create())
        using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
            {
                await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);
                sha256.TransformBlock(buffer, 0, bytesRead, null, 0);
            }
            sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            sha256Hex = Convert.ToHexString(sha256.Hash!).ToLowerInvariant();
        }

        // Content-Addressed sub-folder by first 2 chars of sha256
        var subDir = Path.Combine(_rawDirectory, sha256Hex[..2]);
        Directory.CreateDirectory(subDir);

        var finalFileName = $"{sha256Hex}_{safeName}";
        var finalFullPath = Path.Combine(subDir, finalFileName);

        if (File.Exists(finalFullPath))
        {
            // Already stored with exact SHA256, delete temp
            File.Delete(tempFile);
        }
        else
        {
            File.Move(tempFile, finalFullPath);
        }

        var relativePath = Path.GetRelativePath(_storageRoot, finalFullPath).Replace('\\', '/');
        return (relativePath, finalFullPath, sha256Hex);
    }

    public string GetFullPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Path cannot be empty.", nameof(relativePath));
        }

        var combined = Path.GetFullPath(Path.Combine(_storageRoot, relativePath));
        if (!combined.StartsWith(_storageRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Path traversal detected.");
        }

        return combined;
    }

    public string PrepareRepresentationPath(string docId)
    {
        var safeDocId = SanitizeFilename(docId);
        var reprDir = Path.Combine(_storageRoot, "representations");
        Directory.CreateDirectory(reprDir);
        var fullPath = Path.Combine(reprDir, $"{safeDocId}.repr.json");
        return Path.GetRelativePath(_storageRoot, fullPath).Replace('\\', '/');
    }

    public string PrepareAttachmentsDirectory(string docId)
    {
        var safeDocId = SanitizeFilename(docId);
        var attDir = Path.Combine(_storageRoot, "attachments_tmp", safeDocId);
        Directory.CreateDirectory(attDir);
        return attDir;
    }

    public async Task<string> SaveDerivedTextAsync(string docId, string derivedText, CancellationToken cancellationToken = default)
    {
        var safeDocId = SanitizeFilename(docId);
        var derivedDir = Path.Combine(_storageRoot, "derived");
        Directory.CreateDirectory(derivedDir);
        var fullPath = Path.Combine(derivedDir, $"{safeDocId}.derived.txt");
        await File.WriteAllTextAsync(fullPath, derivedText, System.Text.Encoding.UTF8, cancellationToken);
        return Path.GetRelativePath(_storageRoot, fullPath).Replace('\\', '/');
    }

    public async Task<string> SaveReviewDraftAsync(string docId, string workingDraftJson, CancellationToken cancellationToken = default)
    {
        var safeDocId = SanitizeFilename(docId);
        var reviewDir = Path.Combine(_storageRoot, "reviews");
        Directory.CreateDirectory(reviewDir);
        var fullPath = Path.Combine(reviewDir, $"{safeDocId}.review_draft.json");
        await File.WriteAllTextAsync(fullPath, workingDraftJson, System.Text.Encoding.UTF8, cancellationToken);
        return Path.GetRelativePath(_storageRoot, fullPath).Replace('\\', '/');
    }

    public async Task<string?> ReadReviewDraftAsync(string docId, CancellationToken cancellationToken = default)
    {
        var safeDocId = SanitizeFilename(docId);
        var fullPath = Path.Combine(_storageRoot, "reviews", $"{safeDocId}.review_draft.json");
        if (!File.Exists(fullPath))
        {
            return null;
        }
        return await File.ReadAllTextAsync(fullPath, System.Text.Encoding.UTF8, cancellationToken);
    }

    public async Task<string> ReadAllTextAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var fullPath = GetFullPath(relativePath);
        return await File.ReadAllTextAsync(fullPath, System.Text.Encoding.UTF8, cancellationToken);
    }

    public Stream OpenRead(string relativePath)
    {
        var fullPath = GetFullPath(relativePath);
        return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public bool Exists(string relativePath)
    {
        var fullPath = GetFullPath(relativePath);
        return File.Exists(fullPath);
    }

    private static string SanitizeFilename(string filename)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = string.Concat(filename.Split(invalid, StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(clean) ? "document.bin" : clean;
    }
}
