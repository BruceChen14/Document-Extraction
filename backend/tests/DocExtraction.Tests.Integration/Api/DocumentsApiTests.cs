using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

public class DocumentsApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public DocumentsApiTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task SwaggerJson_ShouldReturnOk()
    {
        var response = await _client.GetAsync("/swagger/v1/swagger.json");
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Swagger failed: {response.StatusCode} - {content}");
    }

    [Fact]
    public async Task HealthCheck_ShouldReturnOk()
    {
        var response = await _client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        Assert.Contains("Healthy", content);
    }

    [Fact]
    public async Task Upload_PdfDocument_ShouldSucceed_AndSupportIdempotency()
    {
        var fileContent = "%PDF-1.4 mock pdf content for testing SI_V1 document ingestion.";
        var idempotencyKey = $"test-key-{Guid.NewGuid():N}";

        using var content = new MultipartFormDataContent();
        var fileBytes = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(fileContent));
        fileBytes.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        content.Add(fileBytes, "file", "booking_confirmation.pdf");
        content.Add(new StringContent("SI_V1"), "targetSchema");
        content.Add(new StringContent("1.0"), "schemaVersion");

        var requestMessage = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload")
        {
            Content = content
        };
        requestMessage.Headers.Add("Idempotency-Key", idempotencyKey);

        // First upload -> 201 Created
        var response = await _client.SendAsync(requestMessage);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var uploadResult = await response.Content.ReadFromJsonAsync<UploadDocumentResponse>();
        Assert.NotNull(uploadResult);
        Assert.NotEmpty(uploadResult.DocId);
        Assert.False(uploadResult.IsDuplicate);

        var docId = uploadResult.DocId;

        // Second upload with SAME Idempotency-Key -> 200 OK with IsDuplicate = true and SAME docId
        using var duplicateContent = new MultipartFormDataContent();
        var duplicateBytes = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(fileContent));
        duplicateBytes.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        duplicateContent.Add(duplicateBytes, "file", "booking_confirmation.pdf");
        duplicateContent.Add(new StringContent("SI_V1"), "targetSchema");

        var duplicateRequest = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload")
        {
            Content = duplicateContent
        };
        duplicateRequest.Headers.Add("Idempotency-Key", idempotencyKey);

        var duplicateResponse = await _client.SendAsync(duplicateRequest);
        Assert.Equal(HttpStatusCode.OK, duplicateResponse.StatusCode);

        var duplicateResult = await duplicateResponse.Content.ReadFromJsonAsync<UploadDocumentResponse>();
        Assert.NotNull(duplicateResult);
        Assert.Equal(docId, duplicateResult.DocId);
        Assert.True(duplicateResult.IsDuplicate);

        // GET /api/documents/{docId}
        var getDocResponse = await _client.GetAsync($"/api/documents/{docId}");
        Assert.Equal(HttpStatusCode.OK, getDocResponse.StatusCode);
        var docJson = await getDocResponse.Content.ReadAsStringAsync();
        Assert.Contains(docId, docJson);
        Assert.Contains("RECEIVED", docJson);

        // GET /api/documents/{docId}/events
        var getEventsResponse = await _client.GetAsync($"/api/documents/{docId}/events");
        Assert.Equal(HttpStatusCode.OK, getEventsResponse.StatusCode);
        var eventsJson = await getEventsResponse.Content.ReadAsStringAsync();
        Assert.Contains("DOCUMENT_RECEIVED", eventsJson);

        // GET /api/documents/{docId}/source
        var getSourceResponse = await _client.GetAsync($"/api/documents/{docId}/source");
        Assert.Equal(HttpStatusCode.OK, getSourceResponse.StatusCode);
        var sourceContent = await getSourceResponse.Content.ReadAsStringAsync();
        Assert.Equal(fileContent, sourceContent);
    }

    [Fact]
    public async Task Upload_UnsupportedSchema_ShouldReturnBadRequest()
    {
        using var content = new MultipartFormDataContent();
        var fileBytes = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("test content"));
        fileBytes.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        content.Add(fileBytes, "file", "test.pdf");
        content.Add(new StringContent("UNSUPPORTED_SCHEMA_XYZ"), "targetSchema");

        var response = await _client.PostAsync("/api/documents/upload", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
