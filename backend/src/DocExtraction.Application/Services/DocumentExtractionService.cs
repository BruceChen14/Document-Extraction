using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.Services;

public class DocumentExtractionService
{
    private readonly IDocumentRepository _documentRepository;
    private readonly ICanonicalSampleRepository _canonicalSampleRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly IDerivedTextBuilder _derivedTextBuilder;
    private readonly PromptAssemblyService _promptAssemblyService;
    private readonly IExtractionProvider _extractionProvider;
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
        ExtractionOptions? options = null)
    {
        _documentRepository = documentRepository;
        _canonicalSampleRepository = canonicalSampleRepository;
        _fileStorageService = fileStorageService;
        _derivedTextBuilder = derivedTextBuilder;
        _promptAssemblyService = promptAssemblyService;
        _extractionProvider = extractionProvider;

        var opt = options ?? new ExtractionOptions();
        _promptVersion = string.IsNullOrWhiteSpace(opt.PromptVersion) ? "SI_V1_PROMPT_1" : opt.PromptVersion;
        _canonicalSampleLimit = opt.CanonicalSampleLimit;
        _maxInputTokens = opt.MaxInputTokens > 0 ? opt.MaxInputTokens : 20000;
    }

    public async Task<ExtractDocumentApiResponse> ExtractDocumentAsync(
        string docId,
        string? modelOverride = null,
        bool useFewShot = true,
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

        // 1. Short transaction: PARSED (or PROCESSING_FAILED) -> EXTRACTING
        doc.ProcessingError = null;
        doc.ErrorStage = null;
        var startEvent = doc.TransitionTo(
            DocumentStatus.EXTRACTING,
            "EXTRACTION_STARTED",
            JsonSerializer.Serialize(new
            {
                provider = _extractionProvider.ProviderName,
                modelOverride,
                promptVersion = _promptVersion,
                useFewShot
            }));
        await _documentRepository.AddEventAsync(startEvent, cancellationToken);
        await _documentRepository.SaveChangesAsync(cancellationToken);

        // 2. Load DocumentRepresentation & build DerivedText OUTSIDE DB transaction
        var reprJsonText = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
        var representation = JsonSerializer.Deserialize<DocumentRepresentationDto>(reprJsonText)
            ?? throw new InvalidDataException($"Failed to deserialize DocumentRepresentation for '{docId}'.");

        var derivedResult = _derivedTextBuilder.Build(representation, blockNamespace: "TARGET", includeQuotedHistory: false);
        var derivedRelativePath = await _fileStorageService.SaveDerivedTextAsync(doc.DocId, derivedResult.DerivedText, cancellationToken);

        // 3. Load Canonical Samples (or empty list for zero-shot baseline)
        List<CanonicalSample> samples = useFewShot && _canonicalSampleLimit > 0
            ? await _canonicalSampleRepository.GetActiveSamplesAsync(
                doc.TargetSchema,
                doc.SchemaVersion,
                doc.SourceType.ToString(),
                _canonicalSampleLimit,
                cancellationToken)
            : new List<CanonicalSample>();

        // 4. Assemble prompt & check token limit (NEVER silently truncate!)
        var assembled = _promptAssemblyService.Assemble(
            doc.TargetSchema,
            doc.SchemaVersion,
            _promptVersion,
            derivedResult.DerivedText,
            samples);

        if (assembled.EstimatedTotalTokens > _maxInputTokens)
        {
            var errPayload = JsonSerializer.Serialize(new[]
            {
                new
                {
                    errorCode = "DOCUMENT_TOO_LONG",
                    severity = "BLOCKING_ERROR",
                    fieldPath = "$",
                    message = $"Estimated input tokens ({assembled.EstimatedTotalTokens}) exceeds configured V1 limit ({_maxInputTokens}). Document routed to human review without truncation."
                }
            });

            doc = (await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken))!;
            doc.DerivedTextPath = derivedRelativePath;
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
                PromptVersion = _promptVersion,
                DerivedTextPath = derivedRelativePath,
                DerivedTextBuilderVersion = derivedResult.BuilderVersion,
                EstimatedInputTokens = assembled.EstimatedTotalTokens,
                CanonicalSampleCount = samples.Count,
                ErrorCode = "DOCUMENT_TOO_LONG",
                ErrorMessage = doc.ProcessingError
            };
        }

        // 5. Invoke LLM Provider OUTSIDE SQLite transaction
        var providerResult = await _extractionProvider.ExtractAsync(
            new ExtractionRequest
            {
                DocId = doc.DocId,
                TargetSchema = doc.TargetSchema,
                SchemaVersion = doc.SchemaVersion,
                ModelOverride = modelOverride,
                SystemPrompt = assembled.SystemPrompt,
                FewShotTurns = assembled.FewShotTurns,
                UserPrompt = assembled.UserPrompt,
                JsonSchemaText = assembled.SchemaJson
            },
            cancellationToken);

        // 6. Commit extraction result in short SQLite transaction
        doc = (await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken))!;
        doc.DerivedTextPath = derivedRelativePath;
        doc.ModelName = providerResult.ModelName;
        doc.PromptVersion = _promptVersion;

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
                    modelName = providerResult.ModelName,
                    promptVersion = _promptVersion,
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
                PromptVersion = _promptVersion,
                DerivedTextPath = derivedRelativePath,
                DerivedTextBuilderVersion = derivedResult.BuilderVersion,
                EstimatedInputTokens = assembled.EstimatedTotalTokens,
                CanonicalSampleCount = samples.Count,
                DurationMs = providerResult.DurationMs,
                ErrorCode = providerResult.ErrorCode,
                ErrorMessage = providerResult.ErrorMessage
            };
        }

        doc.DraftJson = providerResult.NormalizedJson ?? providerResult.RawResponseContent;

        var okEvent = doc.TransitionTo(
            DocumentStatus.EXTRACTED,
            "EXTRACTION_SUCCEEDED",
            JsonSerializer.Serialize(new
            {
                modelName = providerResult.ModelName,
                promptVersion = _promptVersion,
                schemaVersion = doc.SchemaVersion,
                derivedTextBuilderVersion = derivedResult.BuilderVersion,
                canonicalSampleCount = samples.Count,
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
            PromptVersion = _promptVersion,
            DerivedTextPath = derivedRelativePath,
            DerivedTextBuilderVersion = derivedResult.BuilderVersion,
            EstimatedInputTokens = assembled.EstimatedTotalTokens,
            CanonicalSampleCount = samples.Count,
            DurationMs = providerResult.DurationMs,
            DraftJson = doc.DraftJson
        };
    }
}
