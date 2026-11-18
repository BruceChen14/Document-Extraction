namespace DocExtraction.Domain.Enums;

public enum OutboxStatus
{
    PENDING,
    SENT,
    RETRY_WAIT,
    DEAD_LETTER
}
