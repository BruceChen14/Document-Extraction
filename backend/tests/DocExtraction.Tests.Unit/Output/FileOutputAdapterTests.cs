using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Infrastructure.Output;
using Xunit;

namespace DocExtraction.Tests.Unit.Output;

public class FileOutputAdapterTests : IDisposable
{
    private readonly string _tempDir;

    public FileOutputAdapterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"FileOutputAdapterTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task SendAsync_ValidPayload_WritesAtomicallyAndReturnsDestination()
    {
        var adapter = new FileOutputAdapter(new OutputOptions { ExportPath = _tempDir });
        var payload = """{"schema":"SI_V1","data":{"bookingNo":"YMLU12345678"}}""";

        var result = await adapter.SendAsync("DOC-20261205-001:SI_V1:v1.0", payload);

        Assert.True(result.Success);
        Assert.NotNull(result.Destination);
        Assert.True(File.Exists(result.Destination));
        Assert.StartsWith(Path.GetFullPath(_tempDir), Path.GetFullPath(result.Destination!), StringComparison.OrdinalIgnoreCase);

        var written = await File.ReadAllTextAsync(result.Destination!);
        using var doc = JsonDocument.Parse(written);
        Assert.Equal("YMLU12345678", doc.RootElement.GetProperty("data").GetProperty("bookingNo").GetString());
    }

    [Fact]
    public async Task SendAsync_TraversalDispatchKey_SanitizesFilenameAndStaysInsideExportDir()
    {
        var adapter = new FileOutputAdapter(new OutputOptions { ExportPath = _tempDir });
        var result = await adapter.SendAsync("../../etc/passwd", """{"ok":true}""");

        Assert.True(result.Success);
        Assert.NotNull(result.Destination);
        var fullDest = Path.GetFullPath(result.Destination!);
        Assert.StartsWith(Path.GetFullPath(_tempDir), fullDest, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(fullDest));
    }

    [Fact]
    public async Task SendAsync_EmptyPayload_ReturnsFailure()
    {
        var adapter = new FileOutputAdapter(new OutputOptions { ExportPath = _tempDir });
        var result = await adapter.SendAsync("DOC-1", "   ");

        Assert.False(result.Success);
        Assert.Equal("OUTPUT_FAILED", result.ErrorCode);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
