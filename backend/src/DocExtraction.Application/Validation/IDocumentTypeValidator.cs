using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Validation;

public sealed class DocumentTypeValidationContext
{
    public required DocumentSchemaSpec Spec { get; init; }
    public DocumentRepresentationDto? Representation { get; init; }
    public required JsonElement DraftRoot { get; init; }
    public required Dictionary<string, object?> NormalizedData { get; init; }
    public required Dictionary<string, double?> HeaderNumericValues { get; init; }
    public required Dictionary<string, List<Dictionary<string, object?>>> NormalizedChildGroups { get; init; }
    public required Dictionary<string, List<Dictionary<string, double?>>> ChildNumericValues { get; init; }
    public required List<ValidationIssue> Issues { get; init; }
    public required IMasterDataService MasterDataService { get; init; }
    public required IExtractionConfigProvider ConfigProvider { get; init; }
    public SiV1ValidationRulesConfig? RulesOverride { get; init; }
}

/// <summary>
/// Optional document-type-specific validator plugin (Layer 5b-6).
/// Only needed when a schema has specialized algorithms (e.g. ISO 6346 check digit) or complex cross-field rules
/// beyond the built-in declarative bricks in spec.json.
/// </summary>
public interface IDocumentTypeValidator
{
    string PluginKey { get; }
    void Validate(DocumentTypeValidationContext context);
}
