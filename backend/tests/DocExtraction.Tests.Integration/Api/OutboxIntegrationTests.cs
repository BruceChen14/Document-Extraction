using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Enums;
using DocExtraction.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

public class OutboxIntegrationTests
{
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

    private static async Task<string> UploadAndParseAsync(HttpClient client, string relativePath)
    {
        var fullPath = Path.Combine(FindFixturesRoot(), relativePath);
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(fileContent, "File", Path.GetFileName(fullPath));
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"outbox-test-{Guid.NewGuid():N}");

        var uploadResp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();

        var parseResp = await client.PostAsync($"/api/documents/{uploaded!.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);
        return uploaded.DocId;
    }

    private static async Task SeedExtractedDraftAsync(TestWebApplicationFactory factory, string docId, string draftJson)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
        var doc = await db.Documents.FindAsync(docId);
        Assert.NotNull(doc);
        doc!.TransitionTo(DocumentStatus.EXTRACTING);
        doc.DraftJson = draftJson;
        doc.TransitionTo(DocumentStatus.EXTRACTED);
        await db.SaveChangesAsync();
    }

    private const string ValidSimpleDraftJson = """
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

    [Fact]
    public async Task AutoApproved_CreatesOutboxAtomicallyAndDispatchesValidJsonToFile()
    {
        using var factory = TestWebApplicationFactory.Create(enableBackgroundDispatcher: false);
        var client = factory.CreateClient();

        var docId = await UploadAndParseAsync(client, Path.Combine("pdf_native", "si_native_simple.pdf"));
        await SeedExtractedDraftAsync(factory, docId, ValidSimpleDraftJson);

        // 1. Validate -> AUTO_APPROVED -> DISPATCH_PENDING atomically with OutboxMessage
        var valResp = await client.PostAsync($"/api/documents/{docId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);
        var validated = await valResp.Content.ReadFromJsonAsync<ValidateDocumentApiResponse>();
        Assert.Equal("DISPATCH_PENDING", validated!.Status);

        // Verify OutboxMessage exists in PENDING state before dispatch
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var doc = await db.Documents.Include(d => d.OutboxMessages).FirstAsync(d => d.DocId == docId);
            Assert.NotNull(doc.AutoApprovedAt);
            Assert.Null(doc.DispatchedAt);
            Assert.Single(doc.OutboxMessages);
            Assert.Equal(OutboxStatus.PENDING, doc.OutboxMessages.First().Status);
        }

        // 2. Dispatch Now -> FileOutputAdapter writes JSON file and transitions document to DISPATCHED
        var dispatchResp = await client.PostAsync("/api/outbox/dispatch-now", null);
        Assert.Equal(HttpStatusCode.OK, dispatchResp.StatusCode);
        var batch = await dispatchResp.Content.ReadFromJsonAsync<DispatchBatchResultDto>();
        Assert.Equal(1, batch!.SentCount);
        Assert.Single(batch.Results);

        var destination = batch.Results[0].Destination!;
        Assert.True(File.Exists(destination), $"Expected exported file at {destination}");

        var exportedJson = await File.ReadAllTextAsync(destination);
        using var parsedExport = JsonDocument.Parse(exportedJson);
        Assert.Equal("YMLU12345678", parsedExport.RootElement.GetProperty("data").GetProperty("bookingNo").GetString());
        Assert.Equal("TWKHH", parsedExport.RootElement.GetProperty("data").GetProperty("portOfLoading").GetProperty("unlocode").GetString());

        // 3. Document detail shows DISPATCHED + SENT outbox + full event timeline
        var docJson = await client.GetStringAsync($"/api/documents/{docId}");
        using var docDetail = JsonDocument.Parse(docJson);
        Assert.Equal("DISPATCHED", docDetail.RootElement.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, docDetail.RootElement.GetProperty("autoApprovedAt").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, docDetail.RootElement.GetProperty("dispatchedAt").ValueKind);
        Assert.Equal("SENT", docDetail.RootElement.GetProperty("outboxMessages")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task HumanApproved_CreatesOutboxAtomicallyAndDispatchesCorrectedFinalJson()
    {
        using var factory = TestWebApplicationFactory.Create(enableBackgroundDispatcher: false);
        var client = factory.CreateClient();

        var docId = await UploadAndParseAsync(client, Path.Combine("pdf_native", "si_native_table.pdf"));

        var badChecksumDraft = """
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
                "containerNo": { "rawValue": "MSCU7654321", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R3_C1", "quote": "MSCU7654321" }] },
                "isoType": { "rawValue": "20GP", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R3_C2", "quote": "20GP" }] },
                "grossWeight": { "rawValue": "12400 KGS", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R3_C3", "quote": "12400 KGS" }] }
              }
            ],
            "evidence": [{ "blockId": "P1_T1_R1_C1", "quote": "CONTAINER NO." }]
          }
        }
        """;
        await SeedExtractedDraftAsync(factory, docId, badChecksumDraft);

        var valResp = await client.PostAsync($"/api/documents/{docId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);

        // Human corrects container check digit and approves
        var fixedJson = badChecksumDraft.Replace(
            """{ "rawValue": "MSCU7654321", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R3_C1", "quote": "MSCU7654321" }] }""",
            """{ "rawValue": "MSCU7654329", "status": "PRESENT", "origin": "MANUAL", "evidence": [{ "page": 1, "bbox": [0.08, 0.32, 0.35, 0.35], "quote": "MSCU7654329" }] }""");
        using var fixedDoc = JsonDocument.Parse(fixedJson);

        var approveResp = await client.PostAsJsonAsync($"/api/reviews/{docId}/approve", new ApproveReviewRequest
        {
            FinalExtraction = fixedDoc.RootElement,
            Reviewer = "reviewer_01",
            ReviewNote = "Verified check digit"
        });
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
        var approved = await approveResp.Content.ReadFromJsonAsync<ApproveReviewResponse>();
        Assert.Equal("DISPATCH_PENDING", approved!.Status);

        // Dispatch to file
        var dispatchResp = await client.PostAsync("/api/outbox/dispatch-now", null);
        var batch = await dispatchResp.Content.ReadFromJsonAsync<DispatchBatchResultDto>();
        Assert.Equal(1, batch!.SentCount);

        var exported = await File.ReadAllTextAsync(batch.Results[0].Destination!);
        Assert.Contains("MSCU7654329", exported);

        var docDetailJson = await client.GetStringAsync($"/api/documents/{docId}");
        using var docDetail = JsonDocument.Parse(docDetailJson);
        Assert.Equal("DISPATCHED", docDetail.RootElement.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, docDetail.RootElement.GetProperty("humanApprovedAt").ValueKind);
    }

    private sealed class ControllableOutputAdapter : IDocumentOutputAdapter
    {
        public string AdapterName => "CONTROLLABLE_TEST";
        public bool ShouldFail { get; set; } = true;

        public Task<OutputResult> SendAsync(string dispatchKey, string payloadJson, CancellationToken cancellationToken = default)
        {
            if (ShouldFail)
            {
                return Task.FromResult(OutputResult.Fail("OUTPUT_FAILED", "Simulated downstream 503", 503));
            }
            return Task.FromResult(OutputResult.Ok($"mock://downstream/{dispatchKey}", 200));
        }
    }

    [Fact]
    public async Task AdapterFailure_RetriesToDeadLetterAndManualRetryRecovers()
    {
        var adapter = new ControllableOutputAdapter { ShouldFail = true };
        using var factory = TestWebApplicationFactory.Create(
            enableBackgroundDispatcher: false,
            retryLimit: 2,
            overrideOutputAdapter: adapter);
        var client = factory.CreateClient();

        var docId = await UploadAndParseAsync(client, Path.Combine("pdf_native", "si_native_simple.pdf"));
        await SeedExtractedDraftAsync(factory, docId, ValidSimpleDraftJson);
        await client.PostAsync($"/api/documents/{docId}/validate", null);

        // Attempt 1 -> RETRY_WAIT
        var b1 = await (await client.PostAsync("/api/outbox/dispatch-now", null))
            .Content.ReadFromJsonAsync<DispatchBatchResultDto>();
        Assert.Equal(1, b1!.RetryScheduledCount);
        var outboxId = b1.Results[0].OutboxId;

        // Fast-forward NextRetryAt so Attempt 2 is immediately due
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var msg = await db.OutboxMessages.FindAsync(outboxId);
            msg!.NextRetryAt = DateTime.UtcNow.AddSeconds(-5);
            await db.SaveChangesAsync();
        }

        // Attempt 2 -> DEAD_LETTER (RetryLimit = 2)
        var b2 = await (await client.PostAsync("/api/outbox/dispatch-now", null))
            .Content.ReadFromJsonAsync<DispatchBatchResultDto>();
        Assert.Equal(1, b2!.DeadLetterCount);

        // Verify GET /api/outbox?status=DEAD_LETTER lists the failed record
        var dlqJson = await client.GetStringAsync("/api/outbox?status=DEAD_LETTER");
        Assert.Contains(docId, dlqJson);
        Assert.Contains("Simulated downstream 503", dlqJson);

        // Recover downstream and trigger manual retry
        adapter.ShouldFail = false;
        var retryResp = await client.PostAsync($"/api/outbox/{outboxId}/retry", null);
        Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);

        var b3 = await (await client.PostAsync("/api/outbox/dispatch-now", null))
            .Content.ReadFromJsonAsync<DispatchBatchResultDto>();
        Assert.Equal(1, b3!.SentCount);

        var docDetailJson = await client.GetStringAsync($"/api/documents/{docId}");
        using var docDetail = JsonDocument.Parse(docDetailJson);
        Assert.Equal("DISPATCHED", docDetail.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task BackgroundDispatcher_AutomaticallyPollsAndExportsPendingOutbox()
    {
        using var factory = TestWebApplicationFactory.Create(
            enableBackgroundDispatcher: true,
            pollIntervalSeconds: 1);
        var client = factory.CreateClient();

        var docId = await UploadAndParseAsync(client, Path.Combine("pdf_native", "si_native_simple.pdf"));
        await SeedExtractedDraftAsync(factory, docId, ValidSimpleDraftJson);
        await client.PostAsync($"/api/documents/{docId}/validate", null);

        // Wait up to 8s for single serialized BackgroundService to pick up and export file
        string status = "";
        for (int i = 0; i < 16; i++)
        {
            await Task.Delay(500);
            var json = await client.GetStringAsync($"/api/documents/{docId}");
            using var parsed = JsonDocument.Parse(json);
            status = parsed.RootElement.GetProperty("status").GetString() ?? "";
            if (status == "DISPATCHED") break;
        }

        Assert.Equal("DISPATCHED", status);
        var exportedFiles = Directory.GetFiles(factory.ExportPath, "*.json");
        Assert.NotEmpty(exportedFiles);
    }
}
