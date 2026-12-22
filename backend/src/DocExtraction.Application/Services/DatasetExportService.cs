using System.Text.Json.Serialization;
using DocExtraction.Application.DomainCore;
using DocExtraction.Application.Interfaces;

namespace DocExtraction.Application.Services;

public sealed class DatasetChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}

public sealed class DatasetSampleRecord
{
    [JsonPropertyName("sample_id")]
    public string SampleId { get; set; } = string.Empty;

    [JsonPropertyName("task_id")]
    public string TaskId { get; set; } = ShippingDocumentExtractTaskHandler.TaskIdValue;

    [JsonPropertyName("target_schema")]
    public string TargetSchema { get; set; } = string.Empty;

    [JsonPropertyName("schema_version")]
    public string SchemaVersion { get; set; } = "1.0";

    [JsonPropertyName("source_type")]
    public string SourceType { get; set; } = string.Empty;

    [JsonPropertyName("template_group")]
    public string TemplateGroup { get; set; } = "UNGROUPED";

    [JsonPropertyName("was_human_corrected")]
    public bool WasHumanCorrected { get; set; }

    [JsonPropertyName("corrected_fields")]
    public List<string> CorrectedFields { get; set; } = new();

    [JsonPropertyName("messages")]
    public List<DatasetChatMessage> Messages { get; set; } = new();
}

/// <summary>
/// Exports verified extraction documents (DerivedText -> VerifiedExtractionJson) into ChatML JSONL records
/// using the exact same PromptAssemblyService.BuildMinimalSystemHeader(...) as runtime minimal inference.
/// </summary>
public sealed class DatasetExportService
{
    private readonly IMetricsRepository _metricsRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly IDerivedTextBuilder _derivedTextBuilder;

    public DatasetExportService(
        IMetricsRepository metricsRepository,
        IFileStorageService fileStorageService,
        IDerivedTextBuilder derivedTextBuilder)
    {
        _metricsRepository = metricsRepository;
        _fileStorageService = fileStorageService;
        _derivedTextBuilder = derivedTextBuilder;
    }

    public async Task<List<DatasetSampleRecord>> ExportSamplesAsync(
        string? targetSchema = null,
        string? templateGroup = null,
        bool onlyHumanCorrected = false,
        CancellationToken cancellationToken = default)
    {
        var docs = await _metricsRepository.GetDocumentsForMetricsAsync(
            fromUtc: null,
            toUtc: null,
            targetSchema: targetSchema,
            cancellationToken: cancellationToken);

        var results = new List<DatasetSampleRecord>();

        foreach (var doc in docs.OrderBy(d => d.CreatedAt))
        {
            if (string.IsNullOrWhiteSpace(doc.VerifiedExtractionJson))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(templateGroup) &&
                !string.Equals(doc.TemplateGroup?.Trim(), templateGroup.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var correctedFields = doc.ReviewAudits
                .Where(a => string.Equals(a.Action, "FIELD_MODIFIED", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(a.FieldPath))
                .Select(a => a.FieldPath!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var wasHumanCorrected = doc.HumanApprovedAt.HasValue && correctedFields.Count > 0;
            if (onlyHumanCorrected && !wasHumanCorrected)
            {
                continue;
            }

            string? derivedText = null;
            if (!string.IsNullOrWhiteSpace(doc.DerivedTextPath) && _fileStorageService.Exists(doc.DerivedTextPath))
            {
                derivedText = await _fileStorageService.ReadAllTextAsync(doc.DerivedTextPath, cancellationToken);
            }
            else if (!string.IsNullOrWhiteSpace(doc.DocReprPath) && _fileStorageService.Exists(doc.DocReprPath))
            {
                var reprText = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
                var reprDto = System.Text.Json.JsonSerializer.Deserialize<DTOs.DocumentRepresentationDto>(reprText);
                if (reprDto != null)
                {
                    derivedText = _derivedTextBuilder.Build(reprDto, blockNamespace: "TARGET", includeQuotedHistory: false).DerivedText;
                }
            }

            if (string.IsNullOrWhiteSpace(derivedText))
            {
                continue;
            }

            // Character-for-character identical header with minimal inference mode (prevents Train-Serve Skew)
            var systemHeader = PromptAssemblyService.BuildMinimalSystemHeader(
                ShippingDocumentExtractTaskHandler.TaskIdValue,
                doc.TargetSchema,
                doc.SchemaVersion);

            var userContent = $"<TARGET_DOCUMENT>\n{derivedText.Trim()}\n</TARGET_DOCUMENT>";

            results.Add(new DatasetSampleRecord
            {
                SampleId = doc.DocId,
                TaskId = ShippingDocumentExtractTaskHandler.TaskIdValue,
                TargetSchema = doc.TargetSchema,
                SchemaVersion = doc.SchemaVersion,
                SourceType = doc.SourceType.ToString(),
                TemplateGroup = string.IsNullOrWhiteSpace(doc.TemplateGroup) ? "UNGROUPED" : doc.TemplateGroup.Trim(),
                WasHumanCorrected = wasHumanCorrected,
                CorrectedFields = correctedFields,
                Messages = new List<DatasetChatMessage>
                {
                    new() { Role = "system", Content = systemHeader },
                    new() { Role = "user", Content = userContent },
                    new() { Role = "assistant", Content = doc.VerifiedExtractionJson.Trim() }
                }
            });
        }

        return results;
    }
}
