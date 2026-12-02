namespace DocExtraction.Application.DTOs;

public class ParseDocumentRequest
{
    public string DocId { get; set; } = null!;
    public string RawFileFullPath { get; set; } = null!;
    public string OutputJsonFullPath { get; set; } = null!;
    public string AttachmentsDirFullPath { get; set; } = null!;
    public string TargetSchema { get; set; } = "SI_V1";
    public string SchemaVersion { get; set; } = "1.0";
    public string? SourceTypeHint { get; set; }
}

public class ExtractedAttachmentDto
{
    public int Ordinal { get; set; }
    public string Filename { get; set; } = null!;
    public string ContentType { get; set; } = null!;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = null!;
    public bool IsSupported { get; set; }
    public string? UnsupportedReason { get; set; }
    public string? SavedPath { get; set; }
    public string? SuggestedIdempotencyKey { get; set; }
}

public class ParseDocumentResult
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? EffectiveSourceType { get; set; }
    public int PageCount { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<ExtractedAttachmentDto> Attachments { get; set; } = new();
}

public class ParseDocumentApiResponse
{
    public string DocId { get; set; } = null!;
    public string Status { get; set; } = null!;
    public string SourceType { get; set; } = null!;
    public string? RepresentationPath { get; set; }
    public int PageCount { get; set; }
    public List<string> CreatedAttachmentDocIds { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}
