using System.Text.Json;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.DTOs;

public sealed class ExtractionResultListResponse
{
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public List<string> AvailableTemplateGroups { get; set; } = new();
    public List<string> AvailableModelProfiles { get; set; } = new();
    public List<string> AvailableSourceTags { get; set; } = new();
    public List<ExtractionResultSummaryDto> Items { get; set; } = new();
}

public sealed class ExtractionResultSummaryDto
{
    public string DocId { get; set; } = string.Empty;
    public string? OriginalFilename { get; set; }
    public string SourceType { get; set; } = string.Empty;
    public string TargetSchema { get; set; } = string.Empty;
    public string SchemaVersion { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IngestionSource { get; set; } = "GT_IMPORT"; // "LLM_PRIMARY" or "GT_IMPORT"
    public string? ModelName { get; set; }
    public string? ModelProfileId { get; set; }
    public string? InferenceMode { get; set; }
    public string? PromptVersion { get; set; }
    public string? TemplateGroup { get; set; }
    public DateTime ReceivedAt { get; set; }
    public DateTime? ExtractedAt { get; set; }
    public DateTime? DispatchedAt { get; set; }
    public bool HasDraft { get; set; }
    public bool HasFinal { get; set; }
    public bool HasProjectedTables { get; set; }
    public string? ProjectedHeaderTable { get; set; }
    public string? ProjectedHeaderPk { get; set; }
    public int BlockingErrorCount { get; set; }
    public int WarningCount { get; set; }
    public Dictionary<string, string?> HeaderPreview { get; set; } = new();
    public Dictionary<string, int> ChildCounts { get; set; } = new();
    public List<ModelRunSummaryDto> ModelRuns { get; set; } = new();
}

public sealed class ModelRunSummaryDto
{
    public string ModelProfileId { get; set; } = string.Empty;
    public string? ModelName { get; set; }
    public string? InferenceMode { get; set; }
    public long DurationMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public double? LeafNormF1 { get; set; }
    public int BlockingErrorCount { get; set; }
    public int WarningCount { get; set; }
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string? SourceTag { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class ModelRunTableResultDto
{
    public string ModelProfileId { get; set; } = string.Empty;
    public string? ModelName { get; set; }
    public string? InferenceMode { get; set; }
    public long DurationMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public double? LeafNormF1 { get; set; }
    public int BlockingErrorCount { get; set; }
    public int WarningCount { get; set; }
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string? SourceTag { get; set; }
    public DateTime CreatedAt { get; set; }
    public List<TableResultSectionDto> Tables { get; set; } = new();
}

public sealed class TableDrivenExtractionResultResponse
{
    public string DocId { get; set; } = string.Empty;
    public string? OriginalFilename { get; set; }
    public string SourceType { get; set; } = string.Empty;
    public string TargetSchema { get; set; } = string.Empty;
    public string SchemaVersion { get; set; } = string.Empty;
    public string SchemaDisplayName { get; set; } = string.Empty;
    public string? SchemaDescription { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? ModelName { get; set; }
    public string? ModelProfileId { get; set; }
    public string? InferenceMode { get; set; }
    public string? PromptVersion { get; set; }
    public string? TemplateGroup { get; set; }
    public DateTime ReceivedAt { get; set; }
    public DateTime? ExtractedAt { get; set; }
    public DateTime? DispatchedAt { get; set; }
    public bool HasDraft { get; set; }
    public bool HasFinal { get; set; }
    public bool HasProjectedTables { get; set; }
    public string? HeaderTargetTable { get; set; }
    public string? ProjectedHeaderPk { get; set; }
    public List<ValidationIssue> ValidationIssues { get; set; } = new();
    public List<TableResultSectionDto> Tables { get; set; } = new();
    public List<ModelRunTableResultDto> ModelRuns { get; set; } = new();
    public List<TaskExecutionBriefDto> TaskExecutions { get; set; } = new();
    public JsonElement? Representation { get; set; }
}

public sealed class DryRunTableExtractionResponse
{
    public string DocId { get; set; } = string.Empty;
    public string TargetSchema { get; set; } = string.Empty;
    public string SchemaVersion { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string? ModelProfileId { get; set; }
    public string? ModelName { get; set; }
    public string? InferenceMode { get; set; }
    public long DurationMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int BlockingErrorCount { get; set; }
    public int WarningCount { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public List<ValidationIssue> ValidationIssues { get; set; } = new();
    public List<TableResultSectionDto> Tables { get; set; } = new();
}

public sealed class TaskExecutionBriefDto
{
    public string ExecutionId { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string? ModelProfileId { get; set; }
    public string? ModelName { get; set; }
    public string? InferenceMode { get; set; }
    public bool IsDryRun { get; set; }
    public string Status { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public string? ErrorCode { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class TableResultSectionDto
{
    public string TableName { get; set; } = string.Empty;
    public string Role { get; set; } = "HEADER"; // "HEADER" or "CHILD"
    public string GroupKey { get; set; } = "header";
    public string DisplayLabel { get; set; } = string.Empty;
    public string? PrimaryKeyColumn { get; set; }
    public string? ForeignKeyColumn { get; set; }
    public string? LineNoColumn { get; set; }
    public bool Required { get; set; }
    public List<TableColumnDefDto> Columns { get; set; } = new();
    public List<TableRowDto> ModelRows { get; set; } = new();
    public List<TableRowDto> FinalRows { get; set; } = new();
    public List<Dictionary<string, object?>> ProjectedDbRows { get; set; } = new();
}

public sealed class TableColumnDefDto
{
    public string ColumnName { get; set; } = string.Empty;
    public string SqlType { get; set; } = "TEXT";
    public bool Nullable { get; set; } = true;
    public string? FieldKey { get; set; }
    public string Label { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string DataType { get; set; } = "string";
    public bool Required { get; set; }
    public bool IsPrimaryKey { get; set; }
    public bool IsForeignKey { get; set; }
    public bool IsSequence { get; set; }
    public bool IsConstant { get; set; }
    public bool IsMapped { get; set; }
    public bool IsRawColumn { get; set; }
    public bool RequiresInternalMapping { get; set; }
    public string? InternalMappingNote { get; set; }
    public string? ConstantTemplate { get; set; }
    public List<string>? AllowedValues { get; set; }
}

public sealed class TableRowDto
{
    public int RowIndex { get; set; }
    public Dictionary<string, TableCellDto> Cells { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class TableCellDto
{
    public string ColumnName { get; set; } = string.Empty;
    public string? FieldKey { get; set; }
    public string? FieldPath { get; set; }
    public string? Value { get; set; }
    public string? NormalizedValue { get; set; }
    public string Status { get; set; } = "NOT_FOUND"; // PRESENT | NOT_FOUND | UNREADABLE | AMBIGUOUS | SYSTEM | UNMAPPED
    public string Origin { get; set; } = "MODEL"; // MODEL | MANUAL | SYSTEM
    public bool ChangedFromModel { get; set; }
    public string? ModelValue { get; set; }
    public List<TableCellEvidenceDto> Evidence { get; set; } = new();
    public List<ValidationIssue> Issues { get; set; } = new();
}

public sealed class TableCellEvidenceDto
{
    public string? BlockId { get; set; }
    public string? Quote { get; set; }
    public int? Page { get; set; }
    public double[]? Bbox { get; set; }
}
