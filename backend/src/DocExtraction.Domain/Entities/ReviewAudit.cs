namespace DocExtraction.Domain.Entities;

public class ReviewAudit
{
    public long AuditId { get; set; }
    public string DocId { get; set; } = null!;
    public string? Reviewer { get; set; }
    public string Action { get; set; } = null!;
    public string? FieldPath { get; set; }
    public string? OldValueJson { get; set; }
    public string? NewValueJson { get; set; }
    public string? EvidenceJson { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Document Document { get; set; } = null!;
}
