using System.Text.Json;
using DocExtraction.Application.DomainCore;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using DocExtraction.Domain.Validation;
using DocExtraction.Infrastructure.Config;
using Xunit;

namespace DocExtraction.Tests.Unit.DomainCore;

public class DomainCoreTests
{
    private sealed class StubConfigProvider : IExtractionConfigProvider
    {
        public bool SystemPromptLoaded { get; private set; }
        public string LoadSchemaJson(string targetSchema, string schemaVersion) => "{\"type\":\"object\"}";
        public string LoadSystemPrompt(string targetSchema, string promptVersion)
        {
            SystemPromptLoaded = true;
            return "LONG SYSTEM PROMPT RULES";
        }
        public string? LoadValidationRulesJson(string targetSchema) => null;
        public string? ResolveCanonicalSamplesSeedPath(string targetSchema) => null;
        public string? ResolveMasterDataPath(string fileName) => null;
    }

    private sealed class InMemoryDocumentRepository : IDocumentRepository
    {
        public Dictionary<string, Document> Store { get; } = new();
        public int SaveChangesCallCount { get; private set; }
        public int AddEventCallCount { get; private set; }

        public Task<Document?> GetByIdAsync(string docId, bool includeDetails = false, CancellationToken cancellationToken = default)
            => Task.FromResult(Store.TryGetValue(docId, out var doc) ? doc : null);

        public Task<Document?> GetByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default)
            => Task.FromResult(Store.Values.FirstOrDefault(d => d.IdempotencyKey == idempotencyKey));

        public Task<List<Document>> QueryDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default)
            => Task.FromResult(Store.Values.ToList());

        public Task<int> CountDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Store.Count);

        public Task AddAsync(Document document, CancellationToken cancellationToken = default)
        {
            Store[document.DocId] = document;
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Document document, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task AddEventAsync(DocumentEvent docEvent, CancellationToken cancellationToken = default)
        {
            AddEventCallCount++;
            return Task.CompletedTask;
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            SaveChangesCallCount++;
            return Task.FromResult(1);
        }
    }

    private sealed class SpyCanonicalSampleRepository : ICanonicalSampleRepository
    {
        public int GetActiveSamplesCallCount { get; private set; }

        public Task<List<CanonicalSample>> GetActiveSamplesAsync(string targetSchema, string schemaVersion, string? sourceType, int limit, CancellationToken cancellationToken = default)
        {
            GetActiveSamplesCallCount++;
            return Task.FromResult(new List<CanonicalSample>
            {
                new()
                {
                    SampleName = "SpySample",
                    DerivedText = "[P1_B01] SAMPLE",
                    ExpectedJson = "{}"
                }
            });
        }

        public Task<List<CanonicalSample>> ListAsync(string? targetSchema = null, string? schemaVersion = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<CanonicalSample>());
        public Task<CanonicalSample?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
            => Task.FromResult<CanonicalSample?>(null);
        public Task AddAsync(CanonicalSample sample, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> ExistsByNameAsync(string targetSchema, string schemaVersion, string sampleName, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class InMemoryFileStorageService : IFileStorageService
    {
        public Dictionary<string, string> Files { get; } = new();
        public int SaveDerivedTextCallCount { get; private set; }

        public Task<(string relativePath, string fullPath, string sha256)> SaveRawFileAsync(Stream stream, string originalFilename, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public string GetFullPath(string relativePath) => relativePath;
        public string PrepareRepresentationPath(string docId) => $"representations/{docId}.json";
        public string PrepareAttachmentsDirectory(string docId) => $"attachments/{docId}";

        public Task<string> SaveDerivedTextAsync(string docId, string derivedText, CancellationToken cancellationToken = default)
        {
            SaveDerivedTextCallCount++;
            var path = $"derived/{docId}.txt";
            Files[path] = derivedText;
            return Task.FromResult(path);
        }

        public Task<string> SaveReviewDraftAsync(string docId, string workingDraftJson, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<string?> ReadReviewDraftAsync(string docId, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task<string> ReadAllTextAsync(string relativePath, CancellationToken cancellationToken = default)
            => Task.FromResult(Files[relativePath]);

        public Stream OpenRead(string relativePath) => throw new NotImplementedException();
        public bool Exists(string relativePath) => Files.ContainsKey(relativePath);
    }

    private sealed class CapturingExtractionProvider : IExtractionProvider
    {
        public ExtractionRequest? LastRequest { get; private set; }
        public string ProviderName => "StubOllama";
        public string ResponseJson { get; set; } = "{\"schema\":\"SI_V1\",\"schemaVersion\":\"1.0\"}";

        public Task<ExtractionProviderResult> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new ExtractionProviderResult
            {
                Success = true,
                RawResponseContent = ResponseJson,
                NormalizedJson = ResponseJson,
                ModelName = request.ModelOverride ?? "default-model",
                DurationMs = 42,
                PromptTokens = 120,
                CompletionTokens = 80
            });
        }
    }

    private sealed class InMemoryTaskExecutionRepository : ITaskExecutionRepository
    {
        public List<TaskExecution> Records { get; } = new();

        public Task AddAsync(TaskExecution execution, CancellationToken cancellationToken = default)
        {
            Records.Add(execution);
            return Task.CompletedTask;
        }

        public Task<List<TaskExecution>> QueryAsync(string? docId = null, string? taskId = null, bool? isDryRun = null, int limit = 50, CancellationToken cancellationToken = default)
            => Task.FromResult(Records.ToList());

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(1);
    }

    private sealed class StubValidator : IDeterministicValidator
    {
        public ValidationResult Validate(
            string draftOrReviewJson,
            DocumentRepresentationDto representation,
            string expectedSchema,
            string expectedSchemaVersion,
            SiV1ValidationRulesConfig? rulesOverride = null,
            bool allowManualOrigin = false)
        {
            return new ValidationResult
            {
                ValidatorVersion = "V2_STUB",
                NormalizedFinalJson = "{\"meta\":{\"schema\":\"SI_V1\"},\"data\":{\"bookingNo\":\"YMLU12345678\"}}"
            };
        }
    }

    private static string FindConfigRoot()
    {
        return ConfigPathResolver.ResolveConfigRoot("./config");
    }

    private static Document CreateParsedDocument(InMemoryFileStorageService storage, string docId = "DOC-UNIT-001")
    {
        var repr = new DocumentRepresentationDto
        {
            DocId = docId,
            SourceType = "PDF_NATIVE",
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            Pages = new List<PageRepresentationDto>
            {
                new()
                {
                    PageNum = 1,
                    Blocks = new List<DocumentBlockDto>
                    {
                        new() { BlockId = "P1_B01", Type = "text", Text = "BOOKING NO: YMLU12345678", ReadingOrder = 1 }
                    }
                }
            }
        };
        var reprPath = $"representations/{docId}.json";
        storage.Files[reprPath] = JsonSerializer.Serialize(repr);

        var doc = new Document
        {
            DocId = docId,
            IdempotencyKey = $"key-{docId}",
            SourceType = SourceType.PDF_NATIVE,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            RawFilePath = $"raw/{docId}.pdf",
            DocReprPath = reprPath
        };
        doc.TransitionTo(DocumentStatus.PARSING);
        doc.TransitionTo(DocumentStatus.PARSED);
        return doc;
    }

    [Fact]
    public void FileTaskAndModelRegistries_ShouldLoadConfigAndResolvePrecedence()
    {
        var configRoot = FindConfigRoot();
        var taskRegistry = new FileTaskRegistry(configRoot);
        var modelRegistry = new FileModelRegistry(configRoot);

        var task = taskRegistry.GetTask("shipping.document.extract");
        Assert.NotNull(task);
        Assert.True(task!.Enabled);
        Assert.Contains("SI_V1", task.SupportedSchemas);

        // Schema overrides take precedence over defaultModelProfile
        var siProfile = modelRegistry.ResolveProfile(task, "SI_V1");
        Assert.Equal("si-v1-prompt-llama31", siProfile.ProfileId);
        Assert.Equal("prompt", siProfile.InferenceMode);
        Assert.Equal("full", siProfile.PromptMode);

        var oogProfile = modelRegistry.ResolveProfile(task, "OOG_V1");
        Assert.Equal("oog-v1-prompt-llama31", oogProfile.ProfileId);

        var dgProfile = modelRegistry.ResolveProfile(task, "DG_BOOKING_V1");
        Assert.Equal("dg-booking-v1-prompt-llama31", dgProfile.ProfileId);

        // Unregistered schema falls back to task defaultModelProfile
        var fallbackProfile = modelRegistry.ResolveProfile(task, "UNREGISTERED_SCHEMA_V1");
        Assert.Equal("extract-default-prompt", fallbackProfile.ProfileId);

        // Explicit override selects finetuned candidate profile
        var loraProfile = modelRegistry.ResolveProfile(task, "SI_V1", "shipping-doc-lora-v1");
        Assert.Equal("shipping-doc-lora-v1", loraProfile.ProfileId);
        Assert.Equal("finetuned", loraProfile.InferenceMode);
        Assert.Equal("minimal", loraProfile.PromptMode);
        Assert.False(loraProfile.UseFewShot);
    }

    [Fact]
    public async Task TaskRuntime_FinetunedMinimalProfile_ShouldSkipLongSystemPromptAndFewShot()
    {
        var configRoot = FindConfigRoot();
        var taskRegistry = new FileTaskRegistry(configRoot);
        var modelRegistry = new FileModelRegistry(configRoot);

        var configProvider = new StubConfigProvider();
        var docRepo = new InMemoryDocumentRepository();
        var sampleRepo = new SpyCanonicalSampleRepository();
        var storage = new InMemoryFileStorageService();
        var llmProvider = new CapturingExtractionProvider();
        var execRepo = new InMemoryTaskExecutionRepository();

        var doc = CreateParsedDocument(storage, "DOC-LORA-001");
        await docRepo.AddAsync(doc);

        var derivedBuilder = new DerivedTextBuilder();
        var promptSvc = new PromptAssemblyService(configProvider, derivedBuilder);
        var extractionSvc = new DocumentExtractionService(docRepo, sampleRepo, storage, derivedBuilder, promptSvc, llmProvider);
        var handler = new ShippingDocumentExtractTaskHandler(taskRegistry, modelRegistry, docRepo, extractionSvc, new StubValidator());
        var runtime = new TaskRuntime(taskRegistry, new[] { handler }, execRepo);

        var result = await runtime.DispatchAsync(new TaskExecutionContext
        {
            ExecutionId = "",
            TaskId = "shipping.document.extract",
            DocId = doc.DocId,
            ModelProfileOverride = "shipping-doc-lora-v1",
            DryRun = false
        });

        Assert.True(result.Success);
        Assert.Equal("shipping-doc-lora-v1", result.ModelProfileId);
        Assert.Equal("shipping-doc-extractor:v1", result.ResolvedModelName);
        Assert.Equal("finetuned", result.InferenceMode);
        Assert.False(result.IsDryRun);

        // Verify long prompt & few-shot were completely bypassed
        Assert.False(configProvider.SystemPromptLoaded);
        Assert.Equal(0, sampleRepo.GetActiveSamplesCallCount);
        Assert.NotNull(llmProvider.LastRequest);
        Assert.Equal("TASK=EXTRACT SCHEMA=SI_V1 VERSION=1.0 MODE=EVIDENCE_STRICT", llmProvider.LastRequest!.SystemPrompt);
        Assert.Empty(llmProvider.LastRequest.FewShotTurns);
        Assert.DoesNotContain("<OUTPUT_REQUIREMENTS>", llmProvider.LastRequest.UserPrompt);

        // Verify document tracking fields and TaskExecution record persisted
        Assert.Equal(DocumentStatus.EXTRACTED, doc.Status);
        Assert.Equal("shipping-doc-lora-v1", doc.ModelProfileId);
        Assert.Equal("finetuned", doc.InferenceMode);
        Assert.Equal("MINIMAL_TASK_HEADER_V1", doc.PromptVersion);

        Assert.Single(execRepo.Records);
        Assert.Equal("finetuned", execRepo.Records[0].InferenceMode);
        Assert.Equal("shipping-doc-lora-v1", execRepo.Records[0].ModelProfileId);
        Assert.False(execRepo.Records[0].IsDryRun);
        Assert.Equal(120, execRepo.Records[0].PromptTokens);
        Assert.Equal(80, execRepo.Records[0].CompletionTokens);
    }

    [Fact]
    public async Task TaskRuntime_DryRunTrue_ShouldNotMutateDocumentOrWriteDerivedFile()
    {
        var configRoot = FindConfigRoot();
        var taskRegistry = new FileTaskRegistry(configRoot);
        var modelRegistry = new FileModelRegistry(configRoot);

        var configProvider = new StubConfigProvider();
        var docRepo = new InMemoryDocumentRepository();
        var sampleRepo = new SpyCanonicalSampleRepository();
        var storage = new InMemoryFileStorageService();
        var llmProvider = new CapturingExtractionProvider();
        var execRepo = new InMemoryTaskExecutionRepository();

        var doc = CreateParsedDocument(storage, "DOC-DRYRUN-001");
        var initialEventCount = doc.Events.Count;
        await docRepo.AddAsync(doc);

        var derivedBuilder = new DerivedTextBuilder();
        var promptSvc = new PromptAssemblyService(configProvider, derivedBuilder);
        var extractionSvc = new DocumentExtractionService(docRepo, sampleRepo, storage, derivedBuilder, promptSvc, llmProvider);
        var handler = new ShippingDocumentExtractTaskHandler(taskRegistry, modelRegistry, docRepo, extractionSvc, new StubValidator());
        var runtime = new TaskRuntime(taskRegistry, new[] { handler }, execRepo);

        var result = await runtime.DispatchAsync(new TaskExecutionContext
        {
            ExecutionId = "",
            TaskId = "shipping.document.extract",
            DocId = doc.DocId,
            ModelProfileOverride = "shipping-doc-lora-v1",
            DryRun = true
        });

        Assert.True(result.Success);
        Assert.True(result.IsDryRun);
        Assert.Equal("shipping-doc-lora-v1", result.ModelProfileId);
        Assert.Equal("finetuned", result.InferenceMode);

        // Document state, fields, events, and storage must remain completely untouched
        Assert.Equal(DocumentStatus.PARSED, doc.Status);
        Assert.Null(doc.DraftJson);
        Assert.Null(doc.FinalJson);
        Assert.Null(doc.ModelProfileId);
        Assert.Null(doc.InferenceMode);
        Assert.Equal(initialEventCount, doc.Events.Count);
        Assert.Equal(0, docRepo.SaveChangesCallCount);
        Assert.Equal(0, docRepo.AddEventCallCount);
        Assert.Equal(0, storage.SaveDerivedTextCallCount);

        // TaskExecution log must record IsDryRun = true
        Assert.Single(execRepo.Records);
        Assert.True(execRepo.Records[0].IsDryRun);
        Assert.Equal("SUCCEEDED", execRepo.Records[0].Status);

        // DryRun output contains both draftJson and deterministic validation summary
        Assert.NotNull(result.OutputJson);
        using var outputDoc = JsonDocument.Parse(result.OutputJson!);
        Assert.True(outputDoc.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.True(outputDoc.RootElement.GetProperty("validation").GetProperty("isAutoApprovable").GetBoolean());
        Assert.Equal("V2_STUB", outputDoc.RootElement.GetProperty("validation").GetProperty("validatorVersion").GetString());
    }
}
