using System.Text.Json.Serialization;

namespace DocExtraction.Application.DTOs;

public class DocumentRepresentationDto
{
    [JsonPropertyName("representation_version")]
    public string RepresentationVersion { get; set; } = "1.0";

    [JsonPropertyName("doc_id")]
    public string DocId { get; set; } = "";

    [JsonPropertyName("source_type")]
    public string SourceType { get; set; } = "";

    [JsonPropertyName("target_schema")]
    public string TargetSchema { get; set; } = "SI_V1";

    [JsonPropertyName("schema_version")]
    public string SchemaVersion { get; set; } = "1.0";

    [JsonPropertyName("pages")]
    public List<PageRepresentationDto> Pages { get; set; } = new();

    [JsonPropertyName("email")]
    public EmailRepresentationDto? Email { get; set; }
}

public class PageRepresentationDto
{
    [JsonPropertyName("page_num")]
    public int PageNum { get; set; }

    [JsonPropertyName("width_points")]
    public double WidthPoints { get; set; }

    [JsonPropertyName("height_points")]
    public double HeightPoints { get; set; }

    [JsonPropertyName("rotation")]
    public int Rotation { get; set; }

    [JsonPropertyName("coordinate_system")]
    public string CoordinateSystem { get; set; } = "NORMALIZED_TOP_LEFT";

    [JsonPropertyName("source_method")]
    public string SourceMethod { get; set; } = "PDF_NATIVE";

    [JsonPropertyName("blocks")]
    public List<DocumentBlockDto> Blocks { get; set; } = new();
}

public class EmailRepresentationDto
{
    [JsonPropertyName("headers")]
    public EmailHeadersDto Headers { get; set; } = new();

    [JsonPropertyName("latest_body_text")]
    public string LatestBodyText { get; set; } = "";

    [JsonPropertyName("quoted_history_text")]
    public string QuotedHistoryText { get; set; } = "";

    [JsonPropertyName("sanitized_html")]
    public string? SanitizedHtml { get; set; }

    [JsonPropertyName("blocks")]
    public List<DocumentBlockDto> Blocks { get; set; } = new();
}

public class EmailHeadersDto
{
    [JsonPropertyName("subject")]
    public string? Subject { get; set; }

    [JsonPropertyName("from_address")]
    public string? FromAddress { get; set; }

    [JsonPropertyName("to_addresses")]
    public List<string> ToAddresses { get; set; } = new();

    [JsonPropertyName("cc_addresses")]
    public List<string> CcAddresses { get; set; } = new();

    [JsonPropertyName("sent_date")]
    public string? SentDate { get; set; }

    [JsonPropertyName("message_id")]
    public string? MessageId { get; set; }
}

public class DocumentBlockDto
{
    [JsonPropertyName("block_id")]
    public string BlockId { get; set; } = "";

    [JsonPropertyName("type")]
    public string Type { get; set; } = "text";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("reading_order")]
    public int ReadingOrder { get; set; }

    [JsonPropertyName("bbox")]
    public List<double>? Bbox { get; set; }

    [JsonPropertyName("source_method")]
    public string SourceMethod { get; set; } = "PDF_NATIVE";

    [JsonPropertyName("ocr_confidence")]
    public double? OcrConfidence { get; set; }

    [JsonPropertyName("table_id")]
    public string? TableId { get; set; }

    [JsonPropertyName("row")]
    public int? Row { get; set; }

    [JsonPropertyName("col")]
    public int? Col { get; set; }

    [JsonPropertyName("rowspan")]
    public int? Rowspan { get; set; }

    [JsonPropertyName("colspan")]
    public int? Colspan { get; set; }

    [JsonPropertyName("section")]
    public string? Section { get; set; }
}

public class DerivedTextBuildResult
{
    public string DerivedText { get; set; } = "";
    public string BuilderVersion { get; set; } = "1.0";
    public int EstimatedTokens { get; set; }
    public List<string> IncludedBlockIds { get; set; } = new();
    public int ExcludedQuotedBlockCount { get; set; }
}

public class ExtractionChatTurn
{
    public string UserContent { get; set; } = "";
    public string AssistantContent { get; set; } = "";
}

public class ExtractionRequest
{
    public string DocId { get; set; } = "";
    public string TargetSchema { get; set; } = "SI_V1";
    public string SchemaVersion { get; set; } = "1.0";
    public string? ModelOverride { get; set; }
    public string SystemPrompt { get; set; } = "";
    public List<ExtractionChatTurn> FewShotTurns { get; set; } = new();
    public string UserPrompt { get; set; } = "";
    public string? JsonSchemaText { get; set; }
    public double? TemperatureOverride { get; set; }
    public int? ContextWindowOverride { get; set; }
    public int? MaxOutputTokensOverride { get; set; }
    public bool? UseJsonSchemaFormatOverride { get; set; }
    public bool? UseJsonFormatOverride { get; set; }
    public string? BaseUrlOverride { get; set; }
}

public class ExtractionProviderResult
{
    public bool Success { get; set; }
    public string? RawResponseContent { get; set; }
    public string? NormalizedJson { get; set; }
    public string ModelName { get; set; } = "";
    public long DurationMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int RetryCount { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}

public class ExtractDocumentApiResponse
{
    public string DocId { get; set; } = "";
    public string Status { get; set; } = "";
    public string? ModelName { get; set; }
    public string? ModelProfileId { get; set; }
    public string? InferenceMode { get; set; }
    public string? PromptMode { get; set; }
    public string? PromptVersion { get; set; }
    public string? DerivedTextPath { get; set; }
    public string DerivedTextBuilderVersion { get; set; } = "1.0";
    public int EstimatedInputTokens { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int CanonicalSampleCount { get; set; }
    public long DurationMs { get; set; }
    public string? DraftJson { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}

public class ExtractionOptions
{
    public string PromptVersion { get; set; } = "SI_V1_PROMPT_1";
    public int CanonicalSampleLimit { get; set; } = 3;
    public int MaxInputTokens { get; set; } = 20000;
}

public class CreateCanonicalSampleRequest
{
    public string TargetSchema { get; set; } = "SI_V1";
    public string SchemaVersion { get; set; } = "1.0";
    public string? SourceType { get; set; }
    public string SampleName { get; set; } = "";
    public string DerivedText { get; set; } = "";
    public string ExpectedJson { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public int DisplayOrder { get; set; } = 0;
}

public class UpdateCanonicalSampleActiveRequest
{
    public bool IsActive { get; set; }
}
