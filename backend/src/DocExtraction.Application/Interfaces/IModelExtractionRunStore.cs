namespace DocExtraction.Application.Interfaces;

public sealed class ModelExtractionRunRecord
{
    public long Id { get; set; }
    public string DocId { get; set; } = string.Empty;
    public string TargetSchema { get; set; } = string.Empty;
    public string ModelProfileId { get; set; } = string.Empty;
    public string? ModelName { get; set; }
    public string? InferenceMode { get; set; }
    public string? DraftJson { get; set; }
    public string? ValidationIssuesJson { get; set; }
    public long DurationMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public double? LeafNormF1 { get; set; }
    public int BlockingErrorCount { get; set; }
    public int WarningCount { get; set; }
    public bool Success { get; set; } = true;
    public string? ErrorCode { get; set; }
    public string? SourceTag { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public interface IModelExtractionRunStore
{
    Task<List<ModelExtractionRunRecord>> GetByDocIdAsync(
        string docId,
        CancellationToken cancellationToken = default);

    Task<List<ModelExtractionRunRecord>> GetSummariesByDocIdsAsync(
        IEnumerable<string> docIds,
        CancellationToken cancellationToken = default);

    Task UpsertAsync(
        ModelExtractionRunRecord record,
        CancellationToken cancellationToken = default);
}
