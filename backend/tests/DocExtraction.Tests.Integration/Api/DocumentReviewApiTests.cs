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

public class DocumentReviewApiTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly string _fixturesRoot;

    public DocumentReviewApiTests(TestWebApplicationFactory factory)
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

    private async Task<string> CreatePendingReviewDocumentAsync()
    {
        var fullPath = Path.Combine(_fixturesRoot, "pdf_native", "si_native_table.pdf");
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(fileContent, "File", "si_native_table.pdf");
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"review-test-{Guid.NewGuid():N}");
        var uploadResp = await _client.SendAsync(req);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();
        var docId = uploaded!.DocId;

        await _client.PostAsync($"/api/documents/{docId}/parse", null);

        // Draft with bad container checksum MSCU7654321 (should be MSCU7654329)
        var draftWithError = """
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
            doc!.TransitionTo(DocumentStatus.EXTRACTING);
            doc.DraftJson = draftWithError;
            doc.TransitionTo(DocumentStatus.EXTRACTED);
            await db.SaveChangesAsync();
        }

        var valResp = await _client.PostAsync($"/api/documents/{docId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);
        return docId;
    }

    [Fact]
    public async Task ReviewLifecycle_QueueDraftRejectOnErrorAndHumanApproveWithAudit()
    {
        var docId = await CreatePendingReviewDocumentAsync();

        // 1. Appears in review queue
        var queue = await _client.GetFromJsonAsync<List<ReviewQueueItemDto>>("/api/reviews");
        Assert.NotNull(queue);
        Assert.Contains(queue!, q => q.DocId == docId && q.BlockingErrorCount == 1);

        // 2. Get detail
        var detail = await _client.GetFromJsonAsync<ReviewDetailResponse>($"/api/reviews/{docId}");
        Assert.NotNull(detail);
        Assert.Equal("PENDING_REVIEW", detail!.Status);
        Assert.NotNull(detail.Representation);
        Assert.NotNull(detail.WorkingExtraction);
        Assert.Single(detail.ValidationIssues);

        // 3. Attempting to approve while blocking error remains MUST be rejected (422)
        var badApproveResp = await _client.PostAsJsonAsync($"/api/reviews/{docId}/approve", new ApproveReviewRequest
        {
            FinalExtraction = detail.WorkingExtraction!.Value,
            Reviewer = "alice",
            ReviewNote = "Trying to approve without fixing"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badApproveResp.StatusCode);
        var badApprove = await badApproveResp.Content.ReadFromJsonAsync<ApproveReviewResponse>();
        Assert.False(badApprove!.Approved);
        Assert.Equal("PENDING_REVIEW", badApprove.Status);

        // 4. Human corrects MSCU7654321 -> MSCU7654329 (valid ISO 6346) with MANUAL origin & manual bbox evidence
        var fixedJsonStr = detail.WorkingExtraction.Value.GetRawText().Replace(
            """{"rawValue":"MSCU7654321","status":"PRESENT","evidence":[{"blockId":"P1_T1_R3_C1","quote":"MSCU7654321"}]}""",
            """{"rawValue":"MSCU7654329","status":"PRESENT","origin":"MANUAL","evidence":[{"page":1,"bbox":[0.08,0.32,0.35,0.35],"quote":"MSCU7654329 (confirmed with shipper)"}]}""");
        using var fixedDoc = JsonDocument.Parse(fixedJsonStr);

        // 5. Save draft first -> returns 0 blocking errors, preserves original DraftJson untouched
        var saveResp = await _client.PutAsJsonAsync($"/api/reviews/{docId}/draft", new SaveReviewDraftRequest
        {
            WorkingExtraction = fixedDoc.RootElement,
            Reviewer = "alice",
            Note = "Fixed check digit draft"
        });
        Assert.Equal(HttpStatusCode.OK, saveResp.StatusCode);
        var saved = await saveResp.Content.ReadFromJsonAsync<SaveReviewDraftResponse>();
        Assert.Equal(0, saved!.BlockingErrorCount);

        // Re-opening review detail loads saved working copy while original Draft still has MSCU7654321
        var detailAfterSave = await _client.GetFromJsonAsync<ReviewDetailResponse>($"/api/reviews/{docId}");
        Assert.Contains("MSCU7654329", detailAfterSave!.WorkingExtraction!.Value.GetRawText());
        Assert.Contains("MSCU7654321", detailAfterSave.DraftExtraction!.Value.GetRawText());

        // 6. Approve -> succeeds, transitions HUMAN_APPROVED -> DISPATCH_PENDING atomically with Outbox, FinalJson, and Audit diffs!
        var approveResp = await _client.PostAsJsonAsync($"/api/reviews/{docId}/approve", new ApproveReviewRequest
        {
            FinalExtraction = fixedDoc.RootElement,
            Reviewer = "alice",
            ReviewNote = "Confirmed corrected container digit with shipper"
        });
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
        var approved = await approveResp.Content.ReadFromJsonAsync<ApproveReviewResponse>();
        Assert.True(approved!.Approved);
        Assert.Equal("DISPATCH_PENDING", approved.Status);
        Assert.NotNull(approved.FinalJson);
        Assert.Contains("MSCU7654329", approved.FinalJson);
        Assert.True(approved.AuditRecordsCreated >= 2); // FIELD_MODIFIED + APPROVE

        // Verify original DraftJson is STILL untouched and Outbox + HUMAN_APPROVED event recorded
        var docResp = await _client.GetStringAsync($"/api/documents/{docId}");
        Assert.Contains("HUMAN_APPROVED", docResp);
        Assert.Contains("DISPATCH_CREATED", docResp);
        Assert.Contains("FIELD_MODIFIED", docResp);
        Assert.Contains("MSCU7654321", docResp); // Original draft preserved!
    }

    [Fact]
    public async Task Reject_RequiresReasonAndTransitionsToRejected()
    {
        var docId = await CreatePendingReviewDocumentAsync();

        var emptyReasonResp = await _client.PostAsJsonAsync($"/api/reviews/{docId}/reject", new RejectReviewRequest
        {
            Reason = "   ",
            Reviewer = "bob"
        });
        Assert.Equal(HttpStatusCode.BadRequest, emptyReasonResp.StatusCode);

        var rejectResp = await _client.PostAsJsonAsync($"/api/reviews/{docId}/reject", new RejectReviewRequest
        {
            Reason = "Illegible scan; requested resend from customer",
            Reviewer = "bob"
        });
        Assert.Equal(HttpStatusCode.OK, rejectResp.StatusCode);
        var rejected = await rejectResp.Content.ReadFromJsonAsync<RejectReviewResponse>();
        Assert.Equal("REJECTED", rejected!.Status);
    }
}
