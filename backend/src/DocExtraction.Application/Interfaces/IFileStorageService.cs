namespace DocExtraction.Application.Interfaces;

public interface IFileStorageService
{
    Task<(string relativePath, string fullPath, string sha256)> SaveRawFileAsync(Stream stream, string originalFilename, CancellationToken cancellationToken = default);
    string GetFullPath(string relativePath);
    string PrepareRepresentationPath(string docId);
    string PrepareAttachmentsDirectory(string docId);
    Task<string> SaveDerivedTextAsync(string docId, string derivedText, CancellationToken cancellationToken = default);
    Task<string> SaveReviewDraftAsync(string docId, string workingDraftJson, CancellationToken cancellationToken = default);
    Task<string?> ReadReviewDraftAsync(string docId, CancellationToken cancellationToken = default);
    Task<string> ReadAllTextAsync(string relativePath, CancellationToken cancellationToken = default);
    Stream OpenRead(string relativePath);
    bool Exists(string relativePath);
}
