using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.Services;

namespace DocExtraction.Application.DomainCore;

public sealed class ShippingDocumentExtractTaskHandler : IDomainTaskHandler
{
    public const string TaskIdValue = "shipping.document.extract";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ITaskRegistry _taskRegistry;
    private readonly IModelRegistry _modelRegistry;
    private readonly IDocumentRepository _documentRepository;
    private readonly DocumentExtractionService _extractionService;
    private readonly IDeterministicValidator _deterministicValidator;

    public string TaskId => TaskIdValue;

    public ShippingDocumentExtractTaskHandler(
        ITaskRegistry taskRegistry,
        IModelRegistry modelRegistry,
        IDocumentRepository documentRepository,
        DocumentExtractionService extractionService,
        IDeterministicValidator deterministicValidator)
    {
        _taskRegistry = taskRegistry;
        _modelRegistry = modelRegistry;
        _documentRepository = documentRepository;
        _extractionService = extractionService;
        _deterministicValidator = deterministicValidator;
    }

    public async Task<TaskExecutionResult> ExecuteAsync(
        TaskExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.DocId))
        {
            throw new ArgumentException("DocId is required for task 'shipping.document.extract'.", nameof(context));
        }

        var doc = await _documentRepository.GetByIdAsync(context.DocId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{context.DocId}' not found.");
        }

        var targetSchema = string.IsNullOrWhiteSpace(context.TargetSchema)
            ? doc.TargetSchema
            : context.TargetSchema.Trim();

        var taskDef = _taskRegistry.GetTask(TaskId)
            ?? throw new InvalidOperationException($"Task '{TaskId}' is not registered.");

        var profile = _modelRegistry.ResolveProfile(taskDef, targetSchema, context.ModelProfileOverride);

        var modelOverride = ReadStringParameter(context.Parameters, "modelOverride");
        var useFewShotOverride = ReadBoolParameter(context.Parameters, "useFewShot");

        if (context.DryRun)
        {
            return await ExecuteDryRunAsync(
                context,
                profile,
                targetSchema,
                context.SchemaVersion,
                modelOverride,
                useFewShotOverride,
                cancellationToken);
        }

        var response = await _extractionService.ExtractDocumentAsync(
            context.DocId,
            profile,
            modelOverride,
            useFewShotOverride,
            TaskId,
            cancellationToken);

        var succeeded = string.IsNullOrWhiteSpace(response.ErrorCode);

        return new TaskExecutionResult
        {
            ExecutionId = context.ExecutionId,
            TaskId = TaskId,
            Success = succeeded,
            TargetSchema = targetSchema,
            ModelProfileId = response.ModelProfileId ?? profile.ProfileId,
            ResolvedModelName = response.ModelName ?? profile.ModelName,
            InferenceMode = response.InferenceMode ?? profile.InferenceMode,
            IsDryRun = false,
            DurationMs = response.DurationMs,
            PromptTokens = response.PromptTokens,
            CompletionTokens = response.CompletionTokens,
            OutputJson = JsonSerializer.Serialize(response, JsonOptions),
            ErrorCode = response.ErrorCode,
            ErrorMessage = response.ErrorMessage
        };
    }

    private async Task<TaskExecutionResult> ExecuteDryRunAsync(
        TaskExecutionContext context,
        ModelProfile profile,
        string targetSchema,
        string? schemaVersionOverride,
        string? modelOverride,
        bool? useFewShotOverride,
        CancellationToken cancellationToken)
    {
        var outcome = await _extractionService.ExtractDryRunAsync(
            context.DocId!,
            profile,
            targetSchema,
            schemaVersionOverride,
            modelOverride,
            useFewShotOverride,
            TaskId,
            cancellationToken);

        object? validationPayload = null;
        if (outcome.Success && !string.IsNullOrWhiteSpace(outcome.DraftJson) && outcome.Representation != null)
        {
            var validation = _deterministicValidator.Validate(
                outcome.DraftJson,
                outcome.Representation,
                outcome.TargetSchema,
                outcome.SchemaVersion,
                allowManualOrigin: false);

            validationPayload = new
            {
                validatorVersion = validation.ValidatorVersion,
                isAutoApprovable = validation.IsAutoApprovable,
                blockingErrorCount = validation.BlockingErrorCount,
                warningCount = validation.WarningCount,
                issues = validation.Issues,
                normalizedFinalJson = validation.NormalizedFinalJson
            };
        }

        var outputPayload = new
        {
            docId = outcome.DocId,
            targetSchema = outcome.TargetSchema,
            schemaVersion = outcome.SchemaVersion,
            dryRun = true,
            modelProfileId = outcome.ModelProfileId ?? profile.ProfileId,
            modelName = outcome.ModelName ?? profile.ModelName,
            inferenceMode = outcome.InferenceMode,
            promptMode = outcome.PromptMode,
            promptVersion = outcome.PromptVersion,
            derivedTextBuilderVersion = outcome.DerivedTextBuilderVersion,
            estimatedInputTokens = outcome.EstimatedInputTokens,
            promptTokens = outcome.PromptTokens,
            completionTokens = outcome.CompletionTokens,
            canonicalSampleCount = outcome.CanonicalSampleCount,
            durationMs = outcome.DurationMs,
            draftJson = outcome.DraftJson,
            validation = validationPayload,
            errorCode = outcome.ErrorCode,
            errorMessage = outcome.ErrorMessage
        };

        return new TaskExecutionResult
        {
            ExecutionId = context.ExecutionId,
            TaskId = TaskId,
            Success = outcome.Success,
            TargetSchema = outcome.TargetSchema,
            ModelProfileId = outcome.ModelProfileId ?? profile.ProfileId,
            ResolvedModelName = outcome.ModelName ?? profile.ModelName,
            InferenceMode = outcome.InferenceMode,
            IsDryRun = true,
            DurationMs = outcome.DurationMs,
            PromptTokens = outcome.PromptTokens,
            CompletionTokens = outcome.CompletionTokens,
            OutputJson = JsonSerializer.Serialize(outputPayload, JsonOptions),
            ErrorCode = outcome.ErrorCode,
            ErrorMessage = outcome.ErrorMessage
        };
    }

    private static string? ReadStringParameter(IReadOnlyDictionary<string, object?> parameters, string key)
    {
        if (!parameters.TryGetValue(key, out var raw) || raw == null) return null;
        if (raw is string s) return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        if (raw is JsonElement el && el.ValueKind == JsonValueKind.String)
        {
            var str = el.GetString();
            return string.IsNullOrWhiteSpace(str) ? null : str.Trim();
        }
        return raw.ToString();
    }

    private static bool? ReadBoolParameter(IReadOnlyDictionary<string, object?> parameters, string key)
    {
        if (!parameters.TryGetValue(key, out var raw) || raw == null) return null;
        if (raw is bool b) return b;
        if (raw is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out var parsedEl)) return parsedEl;
        }
        if (raw is string s && bool.TryParse(s, out var parsed)) return parsed;
        return null;
    }
}
