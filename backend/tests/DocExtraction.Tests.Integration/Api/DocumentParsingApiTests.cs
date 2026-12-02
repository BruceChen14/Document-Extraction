using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

public class DocumentParsingApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;
    private readonly string _fixturesRoot;

    public DocumentParsingApiTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
        _fixturesRoot = FindFixturesRoot();
    }

    private static string FindFixturesRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "fixtures");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate tests/fixtures directory.");
    }

    private async Task<UploadDocumentResponse> UploadFixtureAsync(string relativeFixturePath, string contentType)
    {
        var fullPath = Path.Combine(_fixturesRoot, relativeFixturePath);
        var bytes = await File.ReadAllBytesAsync(fullPath);

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(fileContent, "File", Path.GetFileName(fullPath));
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"parse-test-{Guid.NewGuid():N}");

        var resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var uploaded = await resp.Content.ReadFromJsonAsync<UploadDocumentResponse>();
        Assert.NotNull(uploaded);
        return uploaded!;
    }

    [Fact]
    public async Task Parse_NativePdfWithTable_ShouldTransitionToParsedAndServeRepresentation()
    {
        var uploaded = await UploadFixtureAsync(Path.Combine("pdf_native", "si_native_table.pdf"), "application/pdf");

        var parseResp = await _client.PostAsync($"/api/documents/{uploaded.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);

        var parsed = await parseResp.Content.ReadFromJsonAsync<ParseDocumentApiResponse>();
        Assert.NotNull(parsed);
        Assert.Equal("PARSED", parsed!.Status);
        Assert.Equal("PDF_NATIVE", parsed.SourceType);
        Assert.Equal(1, parsed.PageCount);

        var reprResp = await _client.GetAsync($"/api/documents/{uploaded.DocId}/representation");
        Assert.Equal(HttpStatusCode.OK, reprResp.StatusCode);
        var reprJson = await reprResp.Content.ReadAsStringAsync();
        Assert.Contains("P1_T1_R2_C1", reprJson);
        Assert.Contains("TGHU1234567", reprJson);
        Assert.Contains("NORMALIZED_TOP_LEFT", reprJson);

        var eventsResp = await _client.GetAsync($"/api/documents/{uploaded.DocId}/events");
        var eventsJson = await eventsResp.Content.ReadAsStringAsync();
        Assert.Contains("PARSING_STARTED", eventsJson);
        Assert.Contains("PARSING_SUCCEEDED", eventsJson);
    }

    [Fact]
    public async Task Parse_EmailWithAttachments_ShouldCreateLinkedChildDocument()
    {
        var uploaded = await UploadFixtureAsync(Path.Combine("email", "si_with_attachments.eml"), "message/rfc822");

        var parseResp = await _client.PostAsync($"/api/documents/{uploaded.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);

        var parsed = await parseResp.Content.ReadFromJsonAsync<ParseDocumentApiResponse>();
        Assert.NotNull(parsed);
        Assert.Equal("PARSED", parsed!.Status);
        Assert.Equal("EMAIL", parsed.SourceType);
        Assert.Single(parsed.CreatedAttachmentDocIds);

        var childDocId = parsed.CreatedAttachmentDocIds[0];
        var childResp = await _client.GetAsync($"/api/documents/{childDocId}");
        Assert.Equal(HttpStatusCode.OK, childResp.StatusCode);

        using var childDoc = JsonDocument.Parse(await childResp.Content.ReadAsStringAsync());
        Assert.Equal(uploaded.DocId, childDoc.RootElement.GetProperty("parentDocId").GetString());
        Assert.Equal("EMAIL_ATTACHMENT", childDoc.RootElement.GetProperty("sourceType").GetString());

        // Child PDF attachment can itself be parsed independently
        var childParseResp = await _client.PostAsync($"/api/documents/{childDocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, childParseResp.StatusCode);
        var childParsed = await childParseResp.Content.ReadFromJsonAsync<ParseDocumentApiResponse>();
        Assert.Equal("PARSED", childParsed!.Status);
    }

    [Fact]
    public async Task Parse_CorruptedPdf_ShouldTransitionToProcessingFailedWithErrorStage()
    {
        var uploaded = await UploadFixtureAsync(Path.Combine("pdf_native", "corrupted.pdf"), "application/pdf");

        var parseResp = await _client.PostAsync($"/api/documents/{uploaded.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);

        var parsed = await parseResp.Content.ReadFromJsonAsync<ParseDocumentApiResponse>();
        Assert.NotNull(parsed);
        Assert.Equal("PROCESSING_FAILED", parsed!.Status);
        Assert.Equal("FILE_CORRUPTED", parsed.ErrorCode);

        var docResp = await _client.GetAsync($"/api/documents/{uploaded.DocId}");
        using var docJson = JsonDocument.Parse(await docResp.Content.ReadAsStringAsync());
        Assert.Equal("PARSING", docJson.RootElement.GetProperty("errorStage").GetString());
        Assert.Contains("FILE_CORRUPTED", docJson.RootElement.GetProperty("processingError").GetString() ?? "");
    }
}
