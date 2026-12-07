namespace DocExtraction.Domain.Entities;

public class TaskExecution
{
    public string ExecutionId { get; set; } = null!;
    public string TaskId { get; set; } = null!;
    public string? DocId { get; set; }
    public string? TargetSchema { get; set; }
    public string? ModelProfileId { get; set; }
    public string? ModelName { get; set; }
    public string? InferenceMode { get; set; }
    public bool IsDryRun { get; set; }
    public string Status { get; set; } = "SUCCEEDED";
    public long DurationMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public string? ErrorCode { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
