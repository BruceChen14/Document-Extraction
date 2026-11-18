namespace DocExtraction.Domain.Entities;

public class DocumentEvent
{
    public long EventId { get; set; }
    public string DocId { get; set; } = null!;
    public string EventType { get; set; } = null!;
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    public string? DetailsJson { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Document Document { get; set; } = null!;
}
