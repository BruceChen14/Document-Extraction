namespace DocExtraction.Domain.Entities;

public class ProjectionLink
{
    public long Id { get; set; }
    public string DocId { get; set; } = null!;
    public string TargetSchema { get; set; } = null!;
    public string TargetTable { get; set; } = null!;
    public string TargetPkJson { get; set; } = null!;
    public DateTime ProjectedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
