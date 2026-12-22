using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Enums;
using DocExtraction.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

public class PhaseV25DatasetExportApiTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly string _fixturesRoot;

    private const string ValidSiSimpleDraft = """
    {
      "schema": "SI_V1",
      "schemaVersion": "1.0",
      "bookingNo": { "rawValue": "YMLU12345678", "status": "PRESENT", "evidence": [{ "blockId": "P1_B02", "quote": "BOOKING NO: YMLU12345678" }] },
      "shipper": { "rawValue": "ABC TRADING CO., LTD", "status": "PRESENT", "evidence": [{ "blockId": "P1_B03", "quote": "SHIPPER: ABC TRADING CO., LTD" }] },
      "consignee": { "rawValue": "XYZ COMPANY LTD", "status": "PRESENT", "evidence": [{ "blockId": "P1_B04", "quote": "CONSIGNEE: XYZ COMPANY LTD" }] },
      "notifyParty": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
      "portOfLoading": { "rawValue": "KAOHSIUNG", "status": "PRESENT", "evidence": [{ "blockId": "P1_B05", "quote": "PORT OF LOADING: KAOHSIUNG" }] },
      "portOfDischarge": { "rawValue": "LOS ANGELES", "status": "PRESENT", "evidence": [{ "blockId": "P1_B06", "quote": "PORT OF DISCHARGE: LOS ANGELES" }] },
      "totalGrossWeight": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
      "containers": {
        "status": "PRESENT",
        "items": [
          {
            "containerNo": { "rawValue": "TGHU1234567", "status": "PRESENT", "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }] },
            "isoType": { "rawValue": "40HQ", "status": "PRESENT", "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }] },
            "grossWeight": { "rawValue": "18500 KGS", "status": "PRESENT", "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }] }
          }
        ],
        "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }]
      }
    }
    """;

    public PhaseV25DatasetExportApiTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _fixturesRoot = FindFixturesRoot();
    }

    private static string FindFixturesRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 10 && dir != null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "fixtures");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate tests/fixtures directory.");
    }

    [Fact]
    public async Task DatasetExportApi_ShouldExportChatMlJsonlMatchingMinimalSystemHeaderAndTemplateGroup()
    {
        var fullPath = Path.Combine(_fixturesRoot, "pdf_native", "si_native_simple.pdf");
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(fileContent, "File", "si_native_simple.pdf");
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"v25-export-{Guid.NewGuid():N}");
        var uploadResp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();
        var docId = uploaded!.DocId;

        await _client.PostAsync($"/api/documents/{docId}/parse", null);

        // Tag templateGroup for Grouped Split
        var patchResp = await _client.PatchAsJsonAsync($"/api/documents/{docId}/template-group", new
        {
            templateGroup = "CARRIER_YML_SI_FORM_A"
        });
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);

        // Seed draft and auto-approve so VerifiedExtractionJson is populated
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var doc = await db.Documents.FindAsync(docId);
            doc!.TransitionTo(DocumentStatus.EXTRACTING);
            doc.DraftJson = ValidSiSimpleDraft;
            doc.TransitionTo(DocumentStatus.EXTRACTED);
            await db.SaveChangesAsync();
        }

        var valResp = await _client.PostAsync($"/api/documents/{docId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);

        // Export JSONL filtered by targetSchema and templateGroup
        var exportResp = await _client.GetAsync("/api/dataset/export?targetSchema=SI_V1&templateGroup=CARRIER_YML_SI_FORM_A");
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
        var jsonl = await exportResp.Content.ReadAsStringAsync();
        var lines = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Single(lines);

        using var record = JsonDocument.Parse(lines[0]);
        var root = record.RootElement;
        Assert.Equal(docId, root.GetProperty("sample_id").GetString());
        Assert.Equal("SI_V1", root.GetProperty("target_schema").GetString());
        Assert.Equal("CARRIER_YML_SI_FORM_A", root.GetProperty("template_group").GetString());

        var messages = root.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());

        var expectedSystemHeader = PromptAssemblyService.BuildMinimalSystemHeader("shipping.document.extract", "SI_V1", "1.0");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal(expectedSystemHeader, messages[0].GetProperty("content").GetString());

        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Contains("<TARGET_DOCUMENT>", messages[1].GetProperty("content").GetString());
        Assert.Contains("YMLU12345678", messages[1].GetProperty("content").GetString());

        Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
        Assert.Contains("KAOHSIUNG", messages[2].GetProperty("content").GetString());
    }
}
