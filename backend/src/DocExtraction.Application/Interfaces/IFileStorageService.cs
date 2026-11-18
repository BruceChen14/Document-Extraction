namespace DocExtraction.Application.Interfaces;

public interface IFileStorageService
{
    Task<(string relativePath, string fullPath, string sha256)> SaveRawFileAsync(Stream stream, string originalFilename, CancellationToken cancellationToken = default);
    string GetFullPath(string relativePath);
    Stream OpenRead(string relativePath);
    bool Exists(string relativePath);
}
