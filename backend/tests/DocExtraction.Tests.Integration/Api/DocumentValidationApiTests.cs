using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Domain.Enums;
using DocExtraction.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

public class DocumentValidationApiTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly string _fixturesRoot;

    public DocumentValidationApiTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _client.Timeout = TimeSpan.FromMinutes(3);
        _fixturesRoot = FindFixturesRoot();
    }

    private static string FindFixturesRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 10 && dir != null; i++)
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

    private async Task<string> UploadAndParseAsync(string relativeFixturePath)
    {
        var fullPath = Path.Combine(_fixturesRoot, relativeFixturePath);
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(fileContent, "File", Path.GetFileName(fullPath));
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"val-test-{Guid.NewGuid():N}");

        var uploadResp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();

        var parseResp = await _client.PostAsync($"/api/documents/{uploaded!.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);
        return uploaded.DocId;
    }

    [Fact]
    public async Task Validate_RealEndToEnd_SimplePdf_ShouldAutoApproveWithNormalizedFinalJson()
    {
        // si_native_simple.pdf has valid ISO 6346 container TGHU1234567, KAOHSIUNG (TWKHH), LOS ANGELES (USLAX), 40HQ (45G1), 18500 KGS
        var docId = await UploadAndParseAsync(Path.Combine("pdf_native", "si_native_simple.pdf"));

        var extractResp = await _client.PostAsync($"/api/documents/{docId}/extract?model=llama3.1:latest&useFewShot=true", null);
        Assert.Equal(HttpStatusCode.OK, extractResp.StatusCode);

        var valResp = await _client.PostAsync($"/api/documents/{docId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);

        var validated = await valResp.Content.ReadFromJsonAsync<ValidateDocumentApiResponse>();
        Assert.NotNull(validated);
        Assert.True(validated!.IsAutoApprovable, $"Unexpected validation issues: {JsonSerializer.Serialize(validated.Issues)}");
        // Phase 6: AUTO_APPROVED atomically enqueues Outbox and transitions to DISPATCH_PENDING in same SQLite transaction
        Assert.Equal("DISPATCH_PENDING", validated.Status);
        Assert.NotNull(validated.FinalJson);

        using var finalDoc = JsonDocument.Parse(validated.FinalJson!);
        var data = finalDoc.RootElement.GetProperty("data");
        Assert.Equal("TWKHH", data.GetProperty("portOfLoading").GetProperty("unlocode").GetString());
        Assert.Equal("USLAX", data.GetProperty("portOfDischarge").GetProperty("unlocode").GetString());
        Assert.Equal("TGHU1234567", data.GetProperty("containers")[0].GetProperty("containerNo").GetString());
        Assert.Equal("45G1", data.GetProperty("containers")[0].GetProperty("isoType").GetString());
        Assert.Equal(18500.0, data.GetProperty("containers")[0].GetProperty("grossWeightKg").GetDouble());

        // Verify autoApprovedAt, events, and outbox message recorded
        var docResp = await _client.GetAsync($"/api/documents/{docId}");
        var docText = await docResp.Content.ReadAsStringAsync();
        Assert.Contains("VALIDATION_COMPLETED", docText);
        Assert.Contains("AUTO_APPROVED", docText);
        Assert.Contains("DISPATCH_CREATED", docText);
    }

    [Fact]
    public async Task Validate_InvalidContainerChecksumInTablePdf_ShouldRouteToPendingReview()
    {
        // si_native_table.pdf contains MSCU7654321 whose ISO 6346 check digit is invalid (expected 9, got 1)
        var docId = await UploadAndParseAsync(Path.Combine("pdf_native", "si_native_table.pdf"));

        // Inject deterministic draft JSON matching si_native_table.pdf blocks so test runs instantaneously and isolates validator behavior
        var draftWithBadChecksum = """
        {
          "schema": "SI_V1",
          "schemaVersion": "1.0",
          "bookingNo": { "rawValue": "YMLU88776655", "status": "PRESENT", "evidence": [{ "blockId": "P1_B02", "quote": "BOOKING NO: YMLU88776655" }] },
          "shipper": { "rawValue": "FORMOSA EXPORT CORP.", "status": "PRESENT", "evidence": [{ "blockId": "P1_B03", "quote": "SHIPPER: FORMOSA EXPORT CORP." }] },
          "consignee": { "rawValue": "PACIFIC IMPORT INC.", "status": "PRESENT", "evidence": [{ "blockId": "P1_B04", "quote": "CONSIGNEE: PACIFIC IMPORT INC." }] },
          "notifyParty": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
          "portOfLoading": { "rawValue": "KAOHSIUNG", "status": "PRESENT", "evidence": [{ "blockId": "P1_B05", "quote": "PORT OF LOADING: KAOHSIUNG" }] },
          "portOfDischarge": { "rawValue": "LOS ANGELES", "status": "PRESENT", "evidence": [{ "blockId": "P1_B06", "quote": "PORT OF DISCHARGE: LOS ANGELES" }] },
          "totalGrossWeight": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
          "containers": {
            "status": "PRESENT",
            "items": [
              {
                "containerNo": { "rawValue": "TGHU1234567", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C1", "quote": "TGHU1234567" }] },
                "isoType": { "rawValue": "40HQ", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C2", "quote": "40HQ" }] },
                "grossWeight": { "rawValue": "18500 KGS", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C3", "quote": "18500 KGS" }] }
              },
              {
                "containerNo": { "rawValue": "MSCU7654321", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R3_C1", "quote": "MSCU7654321" }] },
                "isoType": { "rawValue": "20GP", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R3_C2", "quote": "20GP" }] },
                "grossWeight": { "rawValue": "12400 KGS", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R3_C3", "quote": "12400 KGS" }] }
              }
            ],
            "evidence": [{ "blockId": "P1_T1_R1_C1", "quote": "CONTAINER NO." }]
          }
        }
        """;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var doc = await db.Documents.FindAsync(docId);
            Assert.NotNull(doc);
            doc!.TransitionTo(DocumentStatus.EXTRACTING);
            doc.DraftJson = draftWithBadChecksum;
            doc.TransitionTo(DocumentStatus.EXTRACTED);
            await db.SaveChangesAsync();
        }

        var valResp = await _client.PostAsync($"/api/documents/{docId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);

        var validated = await valResp.Content.ReadFromJsonAsync<ValidateDocumentApiResponse>();
        Assert.NotNull(validated);
        Assert.False(validated!.IsAutoApprovable);
        Assert.Equal("PENDING_REVIEW", validated.Status);
        Assert.Null(validated.FinalJson);
        Assert.Contains(validated.Issues, i => i.ErrorCode == "INVALID_FORMAT_OR_CHECKSUM" && i.FieldPath == "containers.items[1].containerNo");
    }
}
