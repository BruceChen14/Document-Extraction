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

/// <summary>
/// Phase 7 End-to-End & Hardening verification (Spec 17.5 & 18 Phase 7):
/// - Flow A (Auto-Approve -> Outbox -> File Output -> DISPATCHED)
/// - Flow B (Pending Review -> Human Correct -> Re-validate -> Outbox -> File Output -> DISPATCHED)
/// - Metrics Overview / Quality / Fields / Auto-Approval Sampling Audit
/// - Hardening: Correlation ID header, duplicate upload idempotency, unsupported file type, corrupted PDF
/// </summary>
public class Phase7EndToEndAndMetricsTests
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

    private static async Task<string> UploadAndParseAsync(HttpClient client, string relativePath, string? idempotencyKey = null)
    {
        var fullPath = Path.Combine(FindFixturesRoot(), relativePath);
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(fileContent, "File", Path.GetFileName(fullPath));
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", idempotencyKey ?? $"p7-e2e-{Guid.NewGuid():N}");

        var uploadResp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        Assert.True(uploadResp.Headers.Contains("X-Correlation-ID"));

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
        doc.ModelName = "llama3.1:latest";
        doc.PromptVersion = "SI_V1_PROMPT_1";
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

    private const string BadTableDraftJson = """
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

    [Fact]
    public async Task FullClosedLoop_FlowA_FlowB_SamplingAudit_AndMetricsEndpoints()
    {
        using var factory = TestWebApplicationFactory.Create(enableBackgroundDispatcher: false);
        var client = factory.CreateClient();

        // ---- Flow A: Auto-Approve -> Outbox -> File Output -> DISPATCHED ----
        var autoDocId = await UploadAndParseAsync(client, Path.Combine("pdf_native", "si_native_simple.pdf"));
        await SeedExtractedDraftAsync(factory, autoDocId, ValidSimpleDraftJson);
        var valAuto = await client.PostAsync($"/api/documents/{autoDocId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valAuto.StatusCode);

        // ---- Flow B: Pending Review -> Human Correct -> Approve -> Outbox -> File Output -> DISPATCHED ----
        var humanDocId = await UploadAndParseAsync(client, Path.Combine("pdf_native", "si_native_table.pdf"));
        await SeedExtractedDraftAsync(factory, humanDocId, BadTableDraftJson);
        var valHuman = await client.PostAsync($"/api/documents/{humanDocId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valHuman.StatusCode);

        var fixedJson = BadTableDraftJson.Replace(
            """{ "rawValue": "MSCU7654321", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R3_C1", "quote": "MSCU7654321" }] }""",
            """{ "rawValue": "MSCU7654329", "status": "PRESENT", "origin": "MANUAL", "evidence": [{ "page": 1, "bbox": [0.08, 0.32, 0.35, 0.35], "quote": "MSCU7654329" }] }""");
        using var fixedDoc = JsonDocument.Parse(fixedJson);
        var approveResp = await client.PostAsJsonAsync($"/api/reviews/{humanDocId}/approve", new ApproveReviewRequest
        {
            FinalExtraction = fixedDoc.RootElement,
            Reviewer = "qa_reviewer",
            ReviewNote = "Fixed container check digit"
        });
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);

        // Dispatch both outbox payloads to FileOutputAdapter
        var dispatchResp = await client.PostAsync("/api/outbox/dispatch-now", null);
        Assert.Equal(HttpStatusCode.OK, dispatchResp.StatusCode);
        var batch = await dispatchResp.Content.ReadFromJsonAsync<DispatchBatchResultDto>();
        Assert.Equal(2, batch!.SentCount);
        Assert.Equal(2, Directory.GetFiles(factory.ExportPath, "*.json").Length);

        // ---- Auto-Approval Sampling Audit ----
        var sampleResp = await client.GetFromJsonAsync<AutoApprovalAuditSampleResponse>("/api/metrics/audit-sample?rate=0.05&targetSchema=SI_V1");
        Assert.NotNull(sampleResp);
        Assert.Equal(1, sampleResp!.TotalAutoApprovedCount);
        Assert.Contains(sampleResp.Candidates, c => c.DocId == autoDocId && !c.IsAudited);

        var submitAuditResp = await client.PostAsJsonAsync($"/api/metrics/audit-sample/{autoDocId}", new SubmitAutoApprovalAuditRequest
        {
            IsCorrect = true,
            Reviewer = "qa_auditor",
            Note = "All fields match source PDF"
        });
        Assert.Equal(HttpStatusCode.OK, submitAuditResp.StatusCode);

        // ---- Verify GET /api/metrics/overview ----
        var overview = await client.GetFromJsonAsync<MetricsOverviewResponse>("/api/metrics/overview?targetSchema=SI_V1");
        Assert.NotNull(overview);
        Assert.Equal(2, overview!.IngestionCount);
        Assert.Equal(1.0, overview.ParseSuccessRate);
        Assert.Equal(1.0, overview.ExtractionSuccessRate);
        Assert.Equal(1, overview.AutoApprovedCount);
        Assert.Equal(1, overview.HumanReviewCount);
        Assert.Equal(0.5, overview.AutoApprovalCoverage);
        Assert.Equal(0.5, overview.HumanReviewRate);
        Assert.Equal(2, overview.DispatchedCount);
        Assert.Equal(1.0, overview.DispatchSuccessRate);

        // ---- Verify GET /api/metrics/quality ----
        var quality = await client.GetFromJsonAsync<MetricsQualityResponse>("/api/metrics/quality?targetSchema=SI_V1");
        Assert.NotNull(quality);
        Assert.Equal(1, quality!.AutoApprovalSampleAuditedCount);
        Assert.Equal(1.0, quality.AutoApprovalPrecision);
        Assert.Equal("INSUFFICIENT_SAMPLE", quality.PrecisionSampleStatus);
        Assert.NotNull(quality.PrecisionWilsonLower95);
        // 1 exact match (audited auto-approved) + 0 exact match (human corrected containers) = 1/2 = 0.5
        Assert.Equal(2, quality.ExactMatchEvaluatedCount);
        Assert.Equal(1, quality.ExactMatchCount);
        Assert.Equal(0.5, quality.ExactMatchRate);
        Assert.Equal(1, quality.HumanReviewedEvaluatedCount);
        Assert.Equal(0, quality.HumanReviewedExactMatchCount);
        Assert.True(quality.EvidenceValidityRate >= 0.99);

        // ---- Verify GET /api/metrics/fields ----
        var fields = await client.GetFromJsonAsync<MetricsFieldsResponse>("/api/metrics/fields?targetSchema=SI_V1");
        Assert.NotNull(fields);
        Assert.Equal(2, fields!.EvaluatedDocumentCount);
        var bookingField = Assert.Single(fields.Fields, f => f.FieldName == "bookingNo");
        Assert.Equal(1.0, bookingField.AccuracyRate);
        var containersField = Assert.Single(fields.Fields, f => f.FieldName == "containers");
        Assert.Equal(0.5, containersField.AccuracyRate);
        Assert.Contains(containersField.TopErrorCodes, c => c.StartsWith("INVALID_FORMAT_OR_CHECKSUM"));
    }

    [Fact]
    public async Task Hardening_UnsupportedFileType_CorruptedPdf_AndCorrelationIdPropagation()
    {
        using var factory = TestWebApplicationFactory.Create(enableBackgroundDispatcher: false);
        var client = factory.CreateClient();

        // 1. Custom X-Correlation-ID is echoed back
        var healthReq = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        healthReq.Headers.Add("X-Correlation-ID", "corr-test-12345");
        var healthResp = await client.SendAsync(healthReq);
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
        Assert.Equal("corr-test-12345", healthResp.Headers.GetValues("X-Correlation-ID").First());

        // 2. Unsupported file type (.exe) rejected cleanly with 400
        using (var badForm = new MultipartFormDataContent())
        {
            var badFile = new ByteArrayContent(new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
            badForm.Add(badFile, "File", "malware.exe");
            badForm.Add(new StringContent("SI_V1"), "TargetSchema");
            badForm.Add(new StringContent("1.0"), "SchemaVersion");
            var badResp = await client.PostAsync("/api/documents/upload", badForm);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // 3. Corrupted PDF is not silently dropped: tracked as PROCESSING_FAILED in overview metrics
        var corruptedPath = Path.Combine(FindFixturesRoot(), "pdf_native", "corrupted.pdf");
        using var form = new MultipartFormDataContent();
        var bytes = new ByteArrayContent(await File.ReadAllBytesAsync(corruptedPath));
        bytes.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(bytes, "File", "si_corrupted.pdf");
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var upResp = await client.PostAsync("/api/documents/upload", form);
        Assert.Equal(HttpStatusCode.Created, upResp.StatusCode);
        var uploaded = await upResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();

        await client.PostAsync($"/api/documents/{uploaded!.DocId}/parse", null);

        var overview = await client.GetFromJsonAsync<MetricsOverviewResponse>("/api/metrics/overview");
        Assert.Equal(1, overview!.IngestionCount);
        Assert.Equal(1, overview.ProcessingFailedCount);
        Assert.Equal(0.0, overview.ParseSuccessRate);
    }
}
