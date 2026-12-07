using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DomainCore;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Enums;
using DocExtraction.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

public class DomainCoreApiTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;
    private readonly string _fixturesRoot;

    // Valid SI_V1 draft matching tests/fixtures/pdf_native/si_native_simple.pdf blocks
    private const string ValidSimplePdfDraftJson = """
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

    private sealed class DeterministicStubExtractionProvider : IExtractionProvider
    {
        public ExtractionRequest? LastRequest { get; private set; }
        public string ProviderName => "StubOllama";

        public Task<ExtractionProviderResult> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new ExtractionProviderResult
            {
                Success = true,
                RawResponseContent = ValidSimplePdfDraftJson,
                NormalizedJson = ValidSimplePdfDraftJson,
                ModelName = request.ModelOverride ?? "stub-model",
                DurationMs = 12,
                PromptTokens = 150,
                CompletionTokens = 95
            });
        }
    }

    public DomainCoreApiTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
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

    private async Task<string> UploadAndParseSimplePdfAsync(HttpClient client)
    {
        var fullPath = Path.Combine(_fixturesRoot, "pdf_native", "si_native_simple.pdf");
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(fileContent, "File", "si_native_simple.pdf");
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"v2-core-{Guid.NewGuid():N}");
        var uploadResp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();

        var parseResp = await client.PostAsync($"/api/documents/{uploaded!.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);
        return uploaded.DocId;
    }

    [Fact]
    public async Task TasksAndModelsRegistryEndpoints_ShouldExposeRegisteredDefinitions()
    {
        var client = _factory.CreateClient();

        var tasksResp = await client.GetAsync("/api/tasks");
        Assert.Equal(HttpStatusCode.OK, tasksResp.StatusCode);
        var tasks = await tasksResp.Content.ReadFromJsonAsync<List<TaskDefinition>>();
        Assert.NotNull(tasks);
        Assert.Contains(tasks!, t => t.TaskId == "shipping.document.extract" && t.Enabled);

        var singleTaskResp = await client.GetAsync("/api/tasks/shipping.document.extract");
        Assert.Equal(HttpStatusCode.OK, singleTaskResp.StatusCode);

        var missingTaskResp = await client.GetAsync("/api/tasks/nonexistent.task");
        Assert.Equal(HttpStatusCode.NotFound, missingTaskResp.StatusCode);

        var modelsResp = await client.GetAsync("/api/models?taskId=shipping.document.extract");
        Assert.Equal(HttpStatusCode.OK, modelsResp.StatusCode);
        using var modelsDoc = JsonDocument.Parse(await modelsResp.Content.ReadAsStringAsync());
        Assert.Equal("1.0", modelsDoc.RootElement.GetProperty("registryVersion").GetString());
        var profiles = modelsDoc.RootElement.GetProperty("profiles");
        Assert.True(profiles.GetArrayLength() >= 2);

        var loraResp = await client.GetAsync("/api/models/shipping-doc-lora-v1");
        Assert.Equal(HttpStatusCode.OK, loraResp.StatusCode);
        var loraProfile = await loraResp.Content.ReadFromJsonAsync<ModelProfile>();
        Assert.NotNull(loraProfile);
        Assert.Equal("finetuned", loraProfile!.InferenceMode);
        Assert.Equal("minimal", loraProfile.PromptMode);
        Assert.False(loraProfile.UseFewShot);
    }

    [Fact]
    public async Task ExecuteTask_DryRunTrue_AndAutoApproveFlow_ShouldPersistTaskExecutionsAndVerifiedExtractionJson()
    {
        var stubLlm = new DeterministicStubExtractionProvider();
        using var customFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(IExtractionProvider));
                services.AddSingleton<IExtractionProvider>(stubLlm);
            });
        });

        var client = customFactory.CreateClient();
        var docId = await UploadAndParseSimplePdfAsync(client);

        // 1. Execute with dryRun=true and finetuned minimal profile -> MUST NOT mutate Document status or enqueue Outbox
        var dryRunResp = await client.PostAsJsonAsync("/api/tasks/shipping.document.extract/execute", new
        {
            docId,
            modelProfileOverride = "shipping-doc-lora-v1",
            dryRun = true
        });
        Assert.Equal(HttpStatusCode.OK, dryRunResp.StatusCode);

        var dryRunResult = await dryRunResp.Content.ReadFromJsonAsync<TaskExecutionResult>();
        Assert.NotNull(dryRunResult);
        Assert.True(dryRunResult!.Success);
        Assert.True(dryRunResult.IsDryRun);
        Assert.Equal("shipping-doc-lora-v1", dryRunResult.ModelProfileId);
        Assert.Equal("finetuned", dryRunResult.InferenceMode);
        Assert.NotNull(stubLlm.LastRequest);
        Assert.Equal("TASK=EXTRACT SCHEMA=SI_V1 VERSION=1.0 MODE=EVIDENCE_STRICT", stubLlm.LastRequest!.SystemPrompt);
        Assert.Empty(stubLlm.LastRequest.FewShotTurns);

        using (var dryOutput = JsonDocument.Parse(dryRunResult.OutputJson!))
        {
            Assert.True(dryOutput.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.True(dryOutput.RootElement.GetProperty("validation").GetProperty("isAutoApprovable").GetBoolean());
        }

        // Verify Document is STILL in PARSED state with no Outbox messages
        using (var scope = customFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var docAfterDryRun = await db.Documents.AsNoTracking().SingleAsync(d => d.DocId == docId);
            Assert.Equal(DocumentStatus.PARSED, docAfterDryRun.Status);
            Assert.Null(docAfterDryRun.DraftJson);
            Assert.Null(docAfterDryRun.VerifiedExtractionJson);
            Assert.Equal(0, await db.OutboxMessages.CountAsync(o => o.DocId == docId));

            var dryExecs = await db.TaskExecutions.AsNoTracking().Where(e => e.DocId == docId).ToListAsync();
            Assert.Single(dryExecs);
            Assert.True(dryExecs[0].IsDryRun);
            Assert.Equal("shipping-doc-lora-v1", dryExecs[0].ModelProfileId);
        }

        // 2. Execute normally (dryRun=false) -> transitions to EXTRACTED, persists ModelProfileId + InferenceMode
        var realExecResp = await client.PostAsJsonAsync("/api/tasks/shipping.document.extract/execute", new
        {
            docId,
            dryRun = false
        });
        Assert.Equal(HttpStatusCode.OK, realExecResp.StatusCode);
        var realExecResult = await realExecResp.Content.ReadFromJsonAsync<TaskExecutionResult>();
        Assert.NotNull(realExecResult);
        Assert.True(realExecResult!.Success);
        Assert.False(realExecResult.IsDryRun);
        Assert.Equal("si-v1-prompt-llama31", realExecResult.ModelProfileId);
        Assert.Equal("prompt", realExecResult.InferenceMode);

        // 3. Validate -> AUTO_APPROVED -> DISPATCH_PENDING, and documents.verified_extraction_json must be populated!
        var valResp = await client.PostAsync($"/api/documents/{docId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);
        var validated = await valResp.Content.ReadFromJsonAsync<ValidateDocumentApiResponse>();
        Assert.True(validated!.IsAutoApprovable);

        using (var scope = customFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var approvedDoc = await db.Documents.AsNoTracking().SingleAsync(d => d.DocId == docId);
            Assert.Equal(DocumentStatus.DISPATCH_PENDING, approvedDoc.Status);
            Assert.Equal("si-v1-prompt-llama31", approvedDoc.ModelProfileId);
            Assert.Equal("prompt", approvedDoc.InferenceMode);
            Assert.False(string.IsNullOrWhiteSpace(approvedDoc.VerifiedExtractionJson));
            Assert.Equal(approvedDoc.DraftJson, approvedDoc.VerifiedExtractionJson);

            var allExecs = await db.TaskExecutions.AsNoTracking().Where(e => e.DocId == docId).ToListAsync();
            Assert.Equal(2, allExecs.Count);
            Assert.Contains(allExecs, e => e.IsDryRun);
            Assert.Contains(allExecs, e => !e.IsDryRun && e.ModelProfileId == "si-v1-prompt-llama31");
        }

        // 4. Verify executions observability endpoint
        var execListResp = await client.GetAsync($"/api/tasks/executions?docId={docId}");
        Assert.Equal(HttpStatusCode.OK, execListResp.StatusCode);
        using var execListDoc = JsonDocument.Parse(await execListResp.Content.ReadAsStringAsync());
        Assert.Equal(2, execListDoc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task HumanApprove_ShouldPersistVerifiedExtractionJsonSeparatelyFromOriginalDraftJson()
    {
        var client = _factory.CreateClient();
        var fullPath = Path.Combine(_fixturesRoot, "pdf_native", "si_native_table.pdf");
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(fileContent, "File", "si_native_table.pdf");
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var uploadReq = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        uploadReq.Headers.Add("Idempotency-Key", $"v2-verified-{Guid.NewGuid():N}");
        var uploadResp = await client.SendAsync(uploadReq);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();
        var docId = uploaded!.DocId;

        await client.PostAsync($"/api/documents/{docId}/parse", null);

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

        await client.PostAsync($"/api/documents/{docId}/validate", null);

        var fixedJsonStr = draftWithError.Replace(
            """{ "rawValue": "MSCU7654321", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R3_C1", "quote": "MSCU7654321" }] }""",
            """{ "rawValue": "MSCU7654329", "status": "PRESENT", "origin": "MANUAL", "evidence": [{ "page": 1, "bbox": [0.08, 0.32, 0.35, 0.35], "quote": "MSCU7654329" }] }""");
        using var fixedDoc = JsonDocument.Parse(fixedJsonStr);

        var approveResp = await client.PostAsJsonAsync($"/api/reviews/{docId}/approve", new ApproveReviewRequest
        {
            FinalExtraction = fixedDoc.RootElement,
            Reviewer = "v2-tester",
            ReviewNote = "Corrected check digit"
        });
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var doc = await db.Documents.AsNoTracking().SingleAsync(d => d.DocId == docId);
            Assert.Contains("MSCU7654321", doc.DraftJson); // Original draft preserved
            Assert.False(string.IsNullOrWhiteSpace(doc.VerifiedExtractionJson));
            Assert.Contains("MSCU7654329", doc.VerifiedExtractionJson); // Human-verified raw extraction stored
            Assert.Contains("KAOHSIUNG", doc.VerifiedExtractionJson); // Un-normalized raw value kept for SFT
            Assert.Contains("TWKHH", doc.FinalJson); // Normalized final JSON separate
        }
    }
}
