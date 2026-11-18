using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.DTOs;

public class UploadDocumentRequest
{
    public Stream FileStream { get; set; } = null!;
    public string FileName { get; set; } = null!;
    public string TargetSchema { get; set; } = "SI_V1";
    public string? SchemaVersion { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? ParentDocId { get; set; }
    public SourceType? SourceType { get; set; }
}

public class UploadDocumentResponse
{
    public string DocId { get; set; } = null!;
    public DocumentStatus Status { get; set; }
    public bool IsDuplicate { get; set; }
    public string? Sha256 { get; set; }
}

public class DocumentDto
{
    public string DocId { get; set; } = null!;
    public string? ParentDocId { get; set; }
    public string IdempotencyKey { get; set; } = null!;
    public string SourceType { get; set; } = null!;
    public string TargetSchema { get; set; } = null!;
    public string SchemaVersion { get; set; } = null!;
    public string? OriginalFilename { get; set; }
    public string? Sha256 { get; set; }
    public string Status { get; set; } = null!;
    public string? ProcessingError { get; set; }
    public string? ErrorStage { get; set; }
    public DateTime ReceivedAt { get; set; }
    public DateTime? ParsedAt { get; set; }
    public DateTime? ExtractedAt { get; set; }
    public DateTime? AutoApprovedAt { get; set; }
    public DateTime? HumanApprovedAt { get; set; }
    public DateTime? DispatchedAt { get; set; }
}
