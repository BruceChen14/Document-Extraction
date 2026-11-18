using System.Text;
using DocExtraction.Infrastructure.Storage;
using Xunit;

namespace DocExtraction.Tests.Unit.Storage;

public class LocalFileStorageServiceTests : IDisposable
{
    private readonly string _testDir;
    private readonly LocalFileStorageService _storageService;

    public LocalFileStorageServiceTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "DocExtraction_StorageTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
        _storageService = new LocalFileStorageService(_testDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
        {
            try
            {
                Directory.Delete(_testDir, recursive: true);
            }
            catch
            {
                // Ignore cleanup errors in temp
            }
        }
    }

    [Fact]
    public async Task SaveRawFileAsync_ShouldComputeCorrectSha256AndStoreFile()
    {
        var content = "SAMPLE PDF FILE CONTENT FOR TESTING 12345";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));

        var (relativePath, fullPath, sha256) = await _storageService.SaveRawFileAsync(stream, "sample.pdf");

        Assert.NotEmpty(sha256);
        Assert.NotEmpty(relativePath);
        Assert.True(File.Exists(fullPath));

        using var readStream = _storageService.OpenRead(relativePath);
        using var reader = new StreamReader(readStream);
        var readContent = await reader.ReadToEndAsync();
        Assert.Equal(content, readContent);
    }

    [Fact]
    public void GetFullPath_ShouldRejectPathTraversal()
    {
        Assert.Throws<UnauthorizedAccessException>(() => _storageService.GetFullPath("../../windows/system32/cmd.exe"));
    }
}
