using System.Text.Json.Serialization;

namespace DocExtraction.Application.DomainCore;

public sealed class TaskDefinition
{
    [JsonPropertyName("taskId")]
    public string TaskId { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0";

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("inputContract")]
    public string InputContract { get; set; } = string.Empty;

    [JsonPropertyName("outputContract")]
    public string OutputContract { get; set; } = string.Empty;

    [JsonPropertyName("supportedSchemas")]
    public List<string> SupportedSchemas { get; set; } = new();

    [JsonPropertyName("defaultModelProfile")]
    public string DefaultModelProfile { get; set; } = string.Empty;

    [JsonPropertyName("schemaModelOverrides")]
    public Dictionary<string, string> SchemaModelOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;
}

public sealed class ModelRegistryDocument
{
    [JsonPropertyName("registryVersion")]
    public string RegistryVersion { get; set; } = "1.0";

    [JsonPropertyName("profiles")]
    public List<ModelProfile> Profiles { get; set; } = new();
}

public sealed class ModelProfile
{
    [JsonPropertyName("profileId")]
    public string ProfileId { get; set; } = string.Empty;

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "Ollama";

    [JsonPropertyName("modelName")]
    public string ModelName { get; set; } = string.Empty;

    [JsonPropertyName("modelVersion")]
    public string ModelVersion { get; set; } = string.Empty;

    /// <summary>
    /// "prompt" or "finetuned"
    /// </summary>
    [JsonPropertyName("inferenceMode")]
    public string InferenceMode { get; set; } = "prompt";

    /// <summary>
    /// "full", "zero_shot", or "minimal"
    /// </summary>
    [JsonPropertyName("promptMode")]
    public string PromptMode { get; set; } = "full";

    [JsonPropertyName("promptVersion")]
    public string PromptVersion { get; set; } = string.Empty;

    [JsonPropertyName("useFewShot")]
    public bool UseFewShot { get; set; } = true;

    [JsonPropertyName("canonicalSampleLimit")]
    public int CanonicalSampleLimit { get; set; } = 3;

    [JsonPropertyName("useJsonSchemaFormat")]
    public bool UseJsonSchemaFormat { get; set; } = true;

    /// <summary>
    /// Controls fallback Ollama `format: "json"` when UseJsonSchemaFormat is false.
    /// Set to false on finetuned profiles to omit `format` entirely and avoid slow CPU grammar scanning.
    /// </summary>
    [JsonPropertyName("useJsonFormat")]
    public bool? UseJsonFormat { get; set; }

    /// <summary>
    /// Optional per-profile LLM server base URL override (e.g. "http://127.0.0.1:11435" for local PyTorch HF server).
    /// </summary>
    [JsonPropertyName("baseUrl")]
    public string? BaseUrl { get; set; }

    /// <summary>
    /// "full" (default) or "sparse" (finetuned model emits only PRESENT fields; backend hydrates missing fields to NOT_FOUND).
    /// </summary>
    [JsonPropertyName("outputFormat")]
    public string? OutputFormat { get; set; }

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; } = 0.0;

    [JsonPropertyName("contextWindow")]
    public int ContextWindow { get; set; } = 8192;

    [JsonPropertyName("maxOutputTokens")]
    public int MaxOutputTokens { get; set; } = 4096;

    [JsonPropertyName("applicableTasks")]
    public List<string> ApplicableTasks { get; set; } = new();

    [JsonPropertyName("applicableSchemas")]
    public List<string> ApplicableSchemas { get; set; } = new();

    /// <summary>
    /// "ACTIVE", "CANDIDATE", or "DEPRECATED"
    /// </summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "ACTIVE";

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }
}

public sealed record TaskExecutionContext
{
    public required string ExecutionId { get; init; }
    public required string TaskId { get; init; }
    public string? CorrelationId { get; init; }
    public string? DocId { get; init; }
    public string? TargetSchema { get; init; }
    public string? SchemaVersion { get; init; }
    public string? ModelProfileOverride { get; init; }

    /// <summary>
    /// When true (used by Benchmark Harness), executes model inference and deterministic validation
    /// in stateless mode without mutating Document status or enqueuing Outbox messages.
    /// </summary>
    public bool DryRun { get; init; } = false;

    public IReadOnlyDictionary<string, object?> Parameters { get; init; } = new Dictionary<string, object?>();
}

public sealed record TaskExecutionResult
{
    public required string ExecutionId { get; init; }
    public required string TaskId { get; init; }
    public required bool Success { get; init; }
    public string? TargetSchema { get; init; }
    public string? ModelProfileId { get; init; }
    public string? ResolvedModelName { get; init; }
    public string? InferenceMode { get; init; }
    public bool IsDryRun { get; init; }
    public long DurationMs { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public string? OutputJson { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public interface IDomainTaskHandler
{
    string TaskId { get; }
    Task<TaskExecutionResult> ExecuteAsync(TaskExecutionContext context, CancellationToken cancellationToken = default);
}

public interface ITaskRegistry
{
    TaskDefinition? GetTask(string taskId);
    IReadOnlyList<TaskDefinition> ListTasks();
}

public interface IModelRegistry
{
    string RegistryVersion { get; }
    ModelProfile? GetProfile(string profileId);
    IReadOnlyList<ModelProfile> ListProfiles(string? taskId = null, string? targetSchema = null, string? status = null);
    ModelProfile ResolveProfile(TaskDefinition task, string? targetSchema = null, string? profileOverride = null);
}

public interface ITaskRuntime
{
    Task<TaskExecutionResult> DispatchAsync(TaskExecutionContext context, CancellationToken cancellationToken = default);
}
