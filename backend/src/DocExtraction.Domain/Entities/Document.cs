using DocExtraction.Domain.Enums;
using DocExtraction.Domain.Rules;

namespace DocExtraction.Domain.Entities;

public class Document
{
    public string DocId { get; set; } = null!;
    public string? ParentDocId { get; set; }
    public string IdempotencyKey { get; set; } = null!;

    public SourceType SourceType { get; set; }
    public string TargetSchema { get; set; } = null!;
    public string SchemaVersion { get; set; } = null!;

    public string? OriginalFilename { get; set; }
    public string? Sha256 { get; set; }
    public string RawFilePath { get; set; } = null!;
    public string? DocReprPath { get; set; }
    public string? DerivedTextPath { get; set; }

    public string? DraftJson { get; set; }
    public string? FinalJson { get; set; }
    public string? ValidationErrors { get; set; }
    public string? ProcessingError { get; set; }
    public string? ErrorStage { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.RECEIVED;
    public string? ModelName { get; set; }
    public string? PromptVersion { get; set; }

    // V2 Domain-native Core & Learning Data Flywheel fields (nullable for V1 backward compatibility)
    public string? ModelProfileId { get; set; }
    public string? InferenceMode { get; set; }
    public string? VerifiedExtractionJson { get; set; }
    public string? TemplateGroup { get; set; }
    public string? ClassificationJson { get; set; }

    public DateTime ReceivedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ParsedAt { get; set; }
    public DateTime? ExtractedAt { get; set; }
    public DateTime? AutoApprovedAt { get; set; }
    public DateTime? HumanApprovedAt { get; set; }
    public DateTime? DispatchedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Navigation properties
    public Document? ParentDocument { get; set; }
    public ICollection<Document> Attachments { get; set; } = new List<Document>();
    public ICollection<DocumentEvent> Events { get; set; } = new List<DocumentEvent>();
    public ICollection<ReviewAudit> ReviewAudits { get; set; } = new List<ReviewAudit>();
    public ICollection<OutboxMessage> OutboxMessages { get; set; } = new List<OutboxMessage>();

    public DocumentEvent TransitionTo(DocumentStatus newStatus, string? eventType = null, string? detailsJson = null)
    {
        DocumentStateMachine.ValidateTransition(Status, newStatus);
        var oldStatus = Status;
        Status = newStatus;
        UpdatedAt = DateTime.UtcNow;

        switch (newStatus)
        {
            case DocumentStatus.PARSED:
                ParsedAt = DateTime.UtcNow;
                break;
            case DocumentStatus.EXTRACTED:
                ExtractedAt = DateTime.UtcNow;
                break;
            case DocumentStatus.AUTO_APPROVED:
                AutoApprovedAt = DateTime.UtcNow;
                break;
            case DocumentStatus.HUMAN_APPROVED:
                HumanApprovedAt = DateTime.UtcNow;
                break;
            case DocumentStatus.DISPATCHED:
                DispatchedAt = DateTime.UtcNow;
                break;
        }

        var docEvent = new DocumentEvent
        {
            DocId = DocId,
            EventType = eventType ?? $"TRANSITION_TO_{newStatus}",
            FromStatus = oldStatus.ToString(),
            ToStatus = newStatus.ToString(),
            DetailsJson = detailsJson,
            CreatedAt = DateTime.UtcNow
        };

        Events.Add(docEvent);
        return docEvent;
    }
}
