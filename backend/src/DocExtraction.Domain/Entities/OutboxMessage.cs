using DocExtraction.Domain.Enums;

namespace DocExtraction.Domain.Entities;

public class OutboxMessage
{
    public long Id { get; set; }
    public string DocId { get; set; } = null!;
    public string DispatchKey { get; set; } = null!;
    public string PayloadJson { get; set; } = null!;
    public OutboxStatus Status { get; set; } = OutboxStatus.PENDING;
    public int RetryCount { get; set; } = 0;
    public DateTime NextRetryAt { get; set; } = DateTime.UtcNow;
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? SentAt { get; set; }

    public Document Document { get; set; } = null!;
}
