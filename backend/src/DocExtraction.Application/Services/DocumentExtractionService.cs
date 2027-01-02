using System.Text.Json;
using DocExtraction.Application.DomainCore;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.Services;

public sealed class DryRunExtractionOutcome
{
    public required string DocId { get; init; }
    public required string TargetSchema { get; init; }
    public required string SchemaVersion { get; init; }
    public required bool Success { get; init; }
    public string? ModelProfileId { get; init; }
    public string? ModelName { get; init; }
    public string InferenceMode { get; init; } = "prompt";
    public string PromptMode { get; init; } = PromptAssemblyService.PromptModeFull;
    public string PromptVersion { get; init; } = "";
    public string DerivedTextBuilderVersion { get; init; } = "1.0";
    public int EstimatedInputTokens { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int CanonicalSampleCount { get; init; }
    public long DurationMs { get; init; }
    public string? DraftJson { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public DocumentRepresentationDto? Representation { get; init; }
}

public class DocumentExtractionService
{
    private readonly IDocumentRepository _documentRepository;
    private readonly ICanonicalSampleRepository _canonicalSampleRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly IDerivedTextBuilder _derivedTextBuilder;
    private readonly PromptAssemblyService _promptAssemblyService;
    private readonly IExtractionProvider _extractionProvider;
    private readonly ISchemaRegistry? _schemaRegistry;
    private readonly string _promptVersion;
    private readonly int _canonicalSampleLimit;
    private readonly int _maxInputTokens;

    public DocumentExtractionService(
        IDocumentRepository documentRepository,
        ICanonicalSampleRepository canonicalSampleRepository,
        IFileStorageService fileStorageService,
        IDerivedTextBuilder derivedTextBuilder,
        PromptAssemblyService promptAssemblyService,
        IExtractionProvider extractionProvider,
        ExtractionOptions? options = null,
        ISchemaRegistry? schemaRegistry = null)
    {
        _documentRepository = documentRepository;
        _canonicalSampleRepository = canonicalSampleRepository;
        _fileStorageService = fileStorageService;
        _derivedTextBuilder = derivedTextBuilder;
        _promptAssemblyService = promptAssemblyService;
        _extractionProvider = extractionProvider;
        _schemaRegistry = schemaRegistry;

        var opt = options ?? new ExtractionOptions();
        _promptVersion = string.IsNullOrWhiteSpace(opt.PromptVersion) ? "SI_V1_PROMPT_1" : opt.PromptVersion;
        _canonicalSampleLimit = opt.CanonicalSampleLimit;
        _maxInputTokens = opt.MaxInputTokens > 0 ? opt.MaxInputTokens : 20000;
    }

    public Task<ExtractDocumentApiResponse> ExtractDocumentAsync(
        string docId,
        string? modelOverride = null,
        bool useFewShot = true,
        CancellationToken cancellationToken = default)
    {
        return ExtractDocumentAsync(
            docId,
            modelProfile: null,
            modelOverride: modelOverride,
            useFewShotOverride: useFewShot,
            taskId: "shipping.document.extract",
            cancellationToken: cancellationToken);
    }

    public async Task<ExtractDocumentApiResponse> ExtractDocumentAsync(
        string docId,
        ModelProfile? modelProfile,
        string? modelOverride = null,
        bool? useFewShotOverride = null,
        string taskId = "shipping.document.extract",
        CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        if (string.IsNullOrWhiteSpace(doc.DocReprPath) || !_fileStorageService.Exists(doc.DocReprPath))
        {
            throw new InvalidOperationException($"Document '{docId}' does not have a generated DocumentRepresentation. Parse the document first.");
        }

        var settings = ResolveEffectiveSettings(modelProfile, modelOverride, useFewShotOverride);

        // 1. Short transaction: PARSED (or PROCESSING_FAILED) -> EXTRACTING
        doc.ProcessingError = null;
        doc.ErrorStage = null;
        var startEvent = doc.TransitionTo(
            DocumentStatus.EXTRACTING,
            "EXTRACTION_STARTED",
            JsonSerializer.Serialize(new
            {
                provider = _extractionProvider.ProviderName,
                modelProfileId = settings.ModelProfileId,
                modelOverride = settings.EffectiveModelName,
                inferenceMode = settings.InferenceMode,
                promptMode = settings.PromptMode,
                promptVersion = settings.PromptVersion,
                useFewShot = settings.UseFewShot
            }));
        await _documentRepository.AddEventAsync(startEvent, cancellationToken);
        await _documentRepository.SaveChangesAsync(cancellationToken);

        // 2. Load DocumentRepresentation & build DerivedText OUTSIDE DB transaction
        var reprJsonText = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
        var representation = JsonSerializer.Deserialize<DocumentRepresentationDto>(reprJsonText)
            ?? throw new InvalidDataException($"Failed to deserialize DocumentRepresentation for '{docId}'.");

        var derivedResult = _derivedTextBuilder.Build(representation, blockNamespace: "TARGET", includeQuotedHistory: false);
        var derivedRelativePath = await _fileStorageService.SaveDerivedTextAsync(doc.DocId, derivedResult.DerivedText, cancellationToken);

        // 3. Load Canonical Samples only when promptMode == "full" and useFewShot == true
        List<CanonicalSample> samples = settings.ShouldLoadSamples
            ? await _canonicalSampleRepository.GetActiveSamplesAsync(
                doc.TargetSchema,
                doc.SchemaVersion,
                doc.SourceType.ToString(),
                settings.SampleLimit,
                cancellationToken)
            : new List<CanonicalSample>();

        // 4. Assemble prompt & check token limit (NEVER silently truncate!)
        var assembled = _promptAssemblyService.Assemble(
            doc.TargetSchema,
            doc.SchemaVersion,
            settings.PromptVersion,
            derivedResult.DerivedText,
            samples,
            settings.PromptMode,
            taskId,
            settings.OutputFormat);

        if (assembled.EstimatedTotalTokens > _maxInputTokens)
        {
            var errPayload = JsonSerializer.Serialize(new[]
            {
                new
                {
                    errorCode = "DOCUMENT_TOO_LONG",
                    severity = "BLOCKING_ERROR",
                    fieldPath = "$",
                    message = $"Estimated input tokens ({assembled.EstimatedTotalTokens}) exceeds configured limit ({_maxInputTokens}). Document routed to human review without truncation."
                }
            });

            doc = (await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken))!;
            doc.DerivedTextPath = derivedRelativePath;
            doc.ModelProfileId = settings.ModelProfileId;
            doc.InferenceMode = settings.InferenceMode;
            doc.PromptVersion = settings.PromptVersion;
            doc.ValidationErrors = errPayload;
            doc.ErrorStage = "EXTRACTION";
            doc.ProcessingError = $"DOCUMENT_TOO_LONG: Estimated {assembled.EstimatedTotalTokens} tokens > limit {_maxInputTokens}.";

            var reviewEvent = doc.TransitionTo(
                DocumentStatus.PENDING_REVIEW,
                "REVIEW_REQUIRED",
                JsonSerializer.Serialize(new
                {
                    reason = "DOCUMENT_TOO_LONG",
                    estimatedTokens = assembled.EstimatedTotalTokens,
                    maxInputTokens = _maxInputTokens
                }));
            await _documentRepository.AddEventAsync(reviewEvent, cancellationToken);
            await _documentRepository.SaveChangesAsync(cancellationToken);

            return new ExtractDocumentApiResponse
            {
                DocId = doc.DocId,
                Status = doc.Status.ToString(),
                ModelProfileId = settings.ModelProfileId,
                InferenceMode = settings.InferenceMode,
                PromptMode = assembled.PromptMode,
                PromptVersion = settings.PromptVersion,
                DerivedTextPath = derivedRelativePath,
                DerivedTextBuilderVersion = derivedResult.BuilderVersion,
                EstimatedInputTokens = assembled.EstimatedTotalTokens,
                CanonicalSampleCount = assembled.CanonicalSampleCount,
                ErrorCode = "DOCUMENT_TOO_LONG",
                ErrorMessage = doc.ProcessingError
            };
        }

        // 5. Invoke LLM Provider OUTSIDE SQLite transaction
        var providerResult = await _extractionProvider.ExtractAsync(
            BuildExtractionRequest(doc.DocId, doc.TargetSchema, doc.SchemaVersion, settings, assembled),
            cancellationToken);

        // 6. Commit extraction result in short SQLite transaction
        doc = (await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken))!;
        doc.DerivedTextPath = derivedRelativePath;
        doc.ModelName = providerResult.ModelName;
        doc.ModelProfileId = settings.ModelProfileId;
        doc.InferenceMode = settings.InferenceMode;
        doc.PromptVersion = settings.PromptVersion;

        if (!providerResult.Success)
        {
            doc.ErrorStage = "EXTRACTION";
            doc.ProcessingError = $"{providerResult.ErrorCode}: {providerResult.ErrorMessage}";

            var failEvent = doc.TransitionTo(
                DocumentStatus.PROCESSING_FAILED,
                "EXTRACTION_FAILED",
                JsonSerializer.Serialize(new
                {
                    errorCode = providerResult.ErrorCode,
                    errorMessage = providerResult.ErrorMessage,
                    modelProfileId = settings.ModelProfileId,
                    modelName = providerResult.ModelName,
                    inferenceMode = settings.InferenceMode,
                    promptMode = assembled.PromptMode,
                    promptVersion = settings.PromptVersion,
                    durationMs = providerResult.DurationMs,
                    retryCount = providerResult.RetryCount
                }));
            await _documentRepository.AddEventAsync(failEvent, cancellationToken);
            await _documentRepository.SaveChangesAsync(cancellationToken);

            return new ExtractDocumentApiResponse
            {
                DocId = doc.DocId,
                Status = doc.Status.ToString(),
                ModelName = providerResult.ModelName,
                ModelProfileId = settings.ModelProfileId,
                InferenceMode = settings.InferenceMode,
                PromptMode = assembled.PromptMode,
                PromptVersion = settings.PromptVersion,
                DerivedTextPath = derivedRelativePath,
                DerivedTextBuilderVersion = derivedResult.BuilderVersion,
                EstimatedInputTokens = assembled.EstimatedTotalTokens,
                PromptTokens = providerResult.PromptTokens,
                CompletionTokens = providerResult.CompletionTokens,
                CanonicalSampleCount = assembled.CanonicalSampleCount,
                DurationMs = providerResult.DurationMs,
                ErrorCode = providerResult.ErrorCode,
                ErrorMessage = providerResult.ErrorMessage
            };
        }

        var rawDraft = providerResult.NormalizedJson ?? providerResult.RawResponseContent;
        doc.DraftJson = MaybeHydrateSparseJson(rawDraft, doc.TargetSchema, doc.SchemaVersion, settings.OutputFormat, representation);

        var okEvent = doc.TransitionTo(
            DocumentStatus.EXTRACTED,
            "EXTRACTION_SUCCEEDED",
            JsonSerializer.Serialize(new
            {
                modelProfileId = settings.ModelProfileId,
                modelName = providerResult.ModelName,
                inferenceMode = settings.InferenceMode,
                promptMode = assembled.PromptMode,
                promptVersion = settings.PromptVersion,
                schemaVersion = doc.SchemaVersion,
                derivedTextBuilderVersion = derivedResult.BuilderVersion,
                canonicalSampleCount = assembled.CanonicalSampleCount,
                estimatedInputTokens = assembled.EstimatedTotalTokens,
                promptTokens = providerResult.PromptTokens,
                completionTokens = providerResult.CompletionTokens,
                durationMs = providerResult.DurationMs,
                retryCount = providerResult.RetryCount
            }));
        await _documentRepository.AddEventAsync(okEvent, cancellationToken);
        await _documentRepository.SaveChangesAsync(cancellationToken);

        return new ExtractDocumentApiResponse
        {
            DocId = doc.DocId,
            Status = doc.Status.ToString(),
            ModelName = providerResult.ModelName,
            ModelProfileId = settings.ModelProfileId,
            InferenceMode = settings.InferenceMode,
            PromptMode = assembled.PromptMode,
            PromptVersion = settings.PromptVersion,
            DerivedTextPath = derivedRelativePath,
            DerivedTextBuilderVersion = derivedResult.BuilderVersion,
            EstimatedInputTokens = assembled.EstimatedTotalTokens,
            PromptTokens = providerResult.PromptTokens,
            CompletionTokens = providerResult.CompletionTokens,
            CanonicalSampleCount = assembled.CanonicalSampleCount,
            DurationMs = providerResult.DurationMs,
            DraftJson = doc.DraftJson
        };
    }

    /// <summary>
    /// Stateless extraction for DryRun / Benchmark Harness.
    /// Does NOT mutate Document status, Document fields, DocumentEvents, OutboxMessages, or files on disk.
    /// </summary>
    public async Task<DryRunExtractionOutcome> ExtractDryRunAsync(
        string docId,
        ModelProfile? modelProfile,
        string? targetSchemaOverride = null,
        string? schemaVersionOverride = null,
        string? modelOverride = null,
        bool? useFewShotOverride = null,
        string taskId = "shipping.document.extract",
        CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        if (string.IsNullOrWhiteSpace(doc.DocReprPath) || !_fileStorageService.Exists(doc.DocReprPath))
        {
            throw new InvalidOperationException($"Document '{docId}' does not have a generated DocumentRepresentation. Parse the document first.");
        }

        var targetSchema = string.IsNullOrWhiteSpace(targetSchemaOverride) ? doc.TargetSchema : targetSchemaOverride.Trim();
        var schemaVersion = string.IsNullOrWhiteSpace(schemaVersionOverride) ? doc.SchemaVersion : schemaVersionOverride.Trim();
        var settings = ResolveEffectiveSettings(modelProfile, modelOverride, useFewShotOverride);

        var reprJsonText = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
        var representation = JsonSerializer.Deserialize<DocumentRepresentationDto>(reprJsonText)
            ?? throw new InvalidDataException($"Failed to deserialize DocumentRepresentation for '{docId}'.");

        var derivedResult = _derivedTextBuilder.Build(representation, blockNamespace: "TARGET", includeQuotedHistory: false);

        List<CanonicalSample> samples = settings.ShouldLoadSamples
            ? await _canonicalSampleRepository.GetActiveSamplesAsync(
                targetSchema,
                schemaVersion,
                doc.SourceType.ToString(),
                settings.SampleLimit,
                cancellationToken)
            : new List<CanonicalSample>();

        var assembled = _promptAssemblyService.Assemble(
            targetSchema,
            schemaVersion,
            settings.PromptVersion,
            derivedResult.DerivedText,
            samples,
            settings.PromptMode,
            taskId,
            settings.OutputFormat);

        if (assembled.EstimatedTotalTokens > _maxInputTokens)
        {
            return new DryRunExtractionOutcome
            {
                DocId = doc.DocId,
                TargetSchema = targetSchema,
                SchemaVersion = schemaVersion,
                Success = false,
                ModelProfileId = settings.ModelProfileId,
                ModelName = settings.EffectiveModelName,
                InferenceMode = settings.InferenceMode,
                PromptMode = assembled.PromptMode,
                PromptVersion = settings.PromptVersion,
                DerivedTextBuilderVersion = derivedResult.BuilderVersion,
                EstimatedInputTokens = assembled.EstimatedTotalTokens,
                CanonicalSampleCount = assembled.CanonicalSampleCount,
                ErrorCode = "DOCUMENT_TOO_LONG",
                ErrorMessage = $"DOCUMENT_TOO_LONG: Estimated {assembled.EstimatedTotalTokens} tokens > limit {_maxInputTokens}.",
                Representation = representation
            };
        }

        var providerResult = await _extractionProvider.ExtractAsync(
            BuildExtractionRequest(doc.DocId, targetSchema, schemaVersion, settings, assembled),
            cancellationToken);

        return new DryRunExtractionOutcome
        {
            DocId = doc.DocId,
            TargetSchema = targetSchema,
            SchemaVersion = schemaVersion,
            Success = providerResult.Success,
            ModelProfileId = settings.ModelProfileId,
            ModelName = providerResult.ModelName,
            InferenceMode = settings.InferenceMode,
            PromptMode = assembled.PromptMode,
            PromptVersion = settings.PromptVersion,
            DerivedTextBuilderVersion = derivedResult.BuilderVersion,
            EstimatedInputTokens = assembled.EstimatedTotalTokens,
            PromptTokens = providerResult.PromptTokens,
            CompletionTokens = providerResult.CompletionTokens,
            CanonicalSampleCount = assembled.CanonicalSampleCount,
            DurationMs = providerResult.DurationMs,
            DraftJson = providerResult.Success
                ? MaybeHydrateSparseJson(providerResult.NormalizedJson ?? providerResult.RawResponseContent, targetSchema, schemaVersion, settings.OutputFormat, representation)
                : null,
            ErrorCode = providerResult.ErrorCode,
            ErrorMessage = providerResult.ErrorMessage,
            Representation = representation
        };
    }

    private ExtractionRequest BuildExtractionRequest(
        string docId,
        string targetSchema,
        string schemaVersion,
        EffectiveExtractionSettings settings,
        AssembledPrompt assembled)
    {
        return new ExtractionRequest
        {
            DocId = docId,
            TargetSchema = targetSchema,
            SchemaVersion = schemaVersion,
            ModelOverride = settings.EffectiveModelName,
            SystemPrompt = assembled.SystemPrompt,
            FewShotTurns = assembled.FewShotTurns,
            UserPrompt = assembled.UserPrompt,
            JsonSchemaText = assembled.SchemaJson,
            TemperatureOverride = settings.TemperatureOverride,
            ContextWindowOverride = settings.ContextWindowOverride,
            MaxOutputTokensOverride = settings.MaxOutputTokensOverride,
            UseJsonSchemaFormatOverride = settings.UseJsonSchemaFormatOverride,
            UseJsonFormatOverride = settings.UseJsonFormatOverride,
            BaseUrlOverride = settings.BaseUrlOverride
        };
    }

    private EffectiveExtractionSettings ResolveEffectiveSettings(
        ModelProfile? profile,
        string? modelOverride,
        bool? useFewShotOverride)
    {
        var inferenceMode = string.IsNullOrWhiteSpace(profile?.InferenceMode)
            ? "prompt"
            : profile.InferenceMode.Trim().ToLowerInvariant();

        var promptMode = string.IsNullOrWhiteSpace(profile?.PromptMode)
            ? (inferenceMode == "finetuned" ? PromptAssemblyService.PromptModeMinimal : PromptAssemblyService.PromptModeFull)
            : profile.PromptMode.Trim().ToLowerInvariant();

        bool effectiveUseFewShot;
        if (promptMode == PromptAssemblyService.PromptModeMinimal)
        {
            // Minimal mode (finetuned) never injects few-shot examples
            effectiveUseFewShot = false;
        }
        else if (useFewShotOverride.HasValue)
        {
            effectiveUseFewShot = useFewShotOverride.Value;
            if (!effectiveUseFewShot && promptMode == PromptAssemblyService.PromptModeFull)
            {
                promptMode = PromptAssemblyService.PromptModeZeroShot;
            }
            else if (effectiveUseFewShot && promptMode == PromptAssemblyService.PromptModeZeroShot)
            {
                promptMode = PromptAssemblyService.PromptModeFull;
            }
        }
        else
        {
            effectiveUseFewShot = profile?.UseFewShot ?? true;
            if (!effectiveUseFewShot && promptMode == PromptAssemblyService.PromptModeFull)
            {
                promptMode = PromptAssemblyService.PromptModeZeroShot;
            }
        }

        var sampleLimit = effectiveUseFewShot
            ? (profile != null && profile.CanonicalSampleLimit > 0 ? profile.CanonicalSampleLimit : _canonicalSampleLimit)
            : 0;

        var promptVersion = !string.IsNullOrWhiteSpace(profile?.PromptVersion)
            ? profile.PromptVersion.Trim()
            : (promptMode == PromptAssemblyService.PromptModeMinimal ? "MINIMAL_TASK_HEADER_V1" : _promptVersion);

        var effectiveModelName = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : (!string.IsNullOrWhiteSpace(profile?.ModelName) ? profile.ModelName.Trim() : null);

        return new EffectiveExtractionSettings
        {
            ModelProfileId = profile?.ProfileId,
            EffectiveModelName = effectiveModelName,
            InferenceMode = inferenceMode,
            PromptMode = promptMode,
            PromptVersion = promptVersion,
            UseFewShot = effectiveUseFewShot,
            SampleLimit = sampleLimit,
            TemperatureOverride = profile?.Temperature,
            ContextWindowOverride = profile is { ContextWindow: > 0 } ? profile.ContextWindow : null,
            MaxOutputTokensOverride = profile is { MaxOutputTokens: > 0 } ? profile.MaxOutputTokens : null,
            UseJsonSchemaFormatOverride = profile?.UseJsonSchemaFormat,
            UseJsonFormatOverride = profile?.UseJsonFormat,
            BaseUrlOverride = string.IsNullOrWhiteSpace(profile?.BaseUrl) ? null : profile.BaseUrl.Trim(),
            OutputFormat = string.IsNullOrWhiteSpace(profile?.OutputFormat) ? "full" : profile.OutputFormat.Trim().ToLowerInvariant()
        };
    }

    private string? MaybeHydrateSparseJson(
        string? json,
        string targetSchema,
        string schemaVersion,
        string outputFormat,
        DocumentRepresentationDto? representation = null)
    {
        var isSparse = string.Equals(outputFormat, "sparse", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outputFormat, "sparse_ref", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(json) || !isSparse || _schemaRegistry == null)
        {
            return json;
        }

        var spec = _schemaRegistry.GetSpec(targetSchema, schemaVersion);
        if (spec == null)
        {
            return json;
        }

        return SparseExtractionHydrator.HydrateToFullSchema(json, spec, targetSchema, schemaVersion, representation);
    }

    private sealed class EffectiveExtractionSettings
    {
        public string? ModelProfileId { get; init; }
        public string? EffectiveModelName { get; init; }
        public string InferenceMode { get; init; } = "prompt";
        public string PromptMode { get; init; } = PromptAssemblyService.PromptModeFull;
        public string PromptVersion { get; init; } = "SI_V1_PROMPT_1";
        public bool UseFewShot { get; init; }
        public int SampleLimit { get; init; }
        public bool ShouldLoadSamples =>
            UseFewShot &&
            SampleLimit > 0 &&
            PromptMode == PromptAssemblyService.PromptModeFull;
        public double? TemperatureOverride { get; init; }
        public int? ContextWindowOverride { get; init; }
        public int? MaxOutputTokensOverride { get; init; }
        public bool? UseJsonSchemaFormatOverride { get; init; }
        public bool? UseJsonFormatOverride { get; init; }
        public string? BaseUrlOverride { get; init; }
        public string OutputFormat { get; init; } = "full";
    }
}
