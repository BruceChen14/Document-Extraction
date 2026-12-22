namespace DocExtraction.Domain.Enums;

public enum DocumentStatus
{
    RECEIVED,
    PARSING,
    PARSED,
    EXTRACTING,
    EXTRACTED,
    AUTO_APPROVED,
    PENDING_REVIEW,
    HUMAN_APPROVED,
    DISPATCH_PENDING,
    DISPATCHED,
    PROCESSING_FAILED,
    REJECTED,
    SKIPPED
}
