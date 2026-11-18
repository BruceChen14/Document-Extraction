namespace DocExtraction.Domain.Entities;

public class CanonicalSample
{
    public int Id { get; set; }
    public string TargetSchema { get; set; } = null!;
    public string SchemaVersion { get; set; } = null!;
    public string? SourceType { get; set; }
    public string SampleName { get; set; } = null!;
    public string DerivedText { get; set; } = null!;
    public string ExpectedJson { get; set; } = null!;
    public bool IsActive { get; set; } = true;
    public int DisplayOrder { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
