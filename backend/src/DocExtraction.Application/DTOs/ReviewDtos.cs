using System.Text.Json;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.DTOs;

public class ReviewQueueItemDto
{
    public string DocId { get; set; } = "";
    public string? ParentDocId { get; set; }
    public string SourceType { get; set; } = "";
    public string TargetSchema { get; set; } = "";
    public string SchemaVersion { get; set; } = "";
    public string? OriginalFilename { get; set; }
    public string Status { get; set; } = "";
    public string? ModelName { get; set; }
    public string? PromptVersion { get; set; }
    public int BlockingErrorCount { get; set; }
    public int WarningCount { get; set; }
    public List<string> ErrorSummary { get; set; } = new();
    public DateTime ReceivedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class ReviewDetailResponse
{
    public string DocId { get; set; } = "";
    public string? ParentDocId { get; set; }
    public string SourceType { get; set; } = "";
    public string TargetSchema { get; set; } = "";
    public string SchemaVersion { get; set; } = "";
    public string? OriginalFilename { get; set; }
    public string Status { get; set; } = "";
    public string? ModelName { get; set; }
    public string? PromptVersion { get; set; }
    public DateTime ReceivedAt { get; set; }
    public JsonElement? Representation { get; set; }
    public JsonElement? DraftExtraction { get; set; }
    public JsonElement? WorkingExtraction { get; set; }
    public JsonElement? NormalizedPreview { get; set; }
    public JsonElement? FinalExtraction { get; set; }
    public List<ValidationIssue> ValidationIssues { get; set; } = new();
    public List<ReviewAuditDto> ReviewAudits { get; set; } = new();
    public List<ChildDocumentLinkDto> Attachments { get; set; } = new();
}

public class ReviewAuditDto
{
    public long AuditId { get; set; }
    public string? Reviewer { get; set; }
    public string Action { get; set; } = "";
    public string? FieldPath { get; set; }
    public string? OldValueJson { get; set; }
    public string? NewValueJson { get; set; }
    public string? EvidenceJson { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class ChildDocumentLinkDto
{
    public string DocId { get; set; } = "";
    public string? OriginalFilename { get; set; }
    public string SourceType { get; set; } = "";
    public string Status { get; set; } = "";
}

public class SaveReviewDraftRequest
{
    public JsonElement WorkingExtraction { get; set; }
    public string? Reviewer { get; set; }
    public string? Note { get; set; }
}

public class SaveReviewDraftResponse
{
    public string DocId { get; set; } = "";
    public string Status { get; set; } = "";
    public int BlockingErrorCount { get; set; }
    public int WarningCount { get; set; }
    public List<ValidationIssue> Issues { get; set; } = new();
    public JsonElement? NormalizedPreview { get; set; }
    public DateTime SavedAt { get; set; }
}

public class ApproveReviewRequest
{
    public JsonElement FinalExtraction { get; set; }
    public List<string>? AcknowledgedWarnings { get; set; }
    public string? Reviewer { get; set; }
    public string? ReviewNote { get; set; }
}

public class ApproveReviewResponse
{
    public bool Approved { get; set; }
    public string DocId { get; set; } = "";
    public string Status { get; set; } = "";
    public int BlockingErrorCount { get; set; }
    public int WarningCount { get; set; }
    public List<ValidationIssue> Issues { get; set; } = new();
    public string? FinalJson { get; set; }
    public int AuditRecordsCreated { get; set; }
}

public class RejectReviewRequest
{
    public string Reason { get; set; } = "";
    public string? Reviewer { get; set; }
}

public class RejectReviewResponse
{
    public string DocId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Reason { get; set; } = "";
}
