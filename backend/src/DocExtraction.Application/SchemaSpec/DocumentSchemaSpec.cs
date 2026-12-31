using System.Text.Json.Serialization;

namespace DocExtraction.Application.SchemaSpec;

public sealed class SchemaRegistryDocument
{
    [JsonPropertyName("registryVersion")]
    public string RegistryVersion { get; set; } = "1.0";

    [JsonPropertyName("schemas")]
    public List<SchemaRegistryEntry> Schemas { get; set; } = new();
}

public sealed class SchemaRegistryEntry
{
    [JsonPropertyName("targetSchema")]
    public string TargetSchema { get; set; } = string.Empty;

    [JsonPropertyName("schemaVersion")]
    public string SchemaVersion { get; set; } = "1.0";

    [JsonPropertyName("packDirectory")]
    public string PackDirectory { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;
}

public sealed class SchemaLoadError
{
    public string TargetSchema { get; init; } = string.Empty;
    public string PackDirectory { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
}

public sealed class DocumentSchemaSpec
{
    [JsonPropertyName("targetSchema")]
    public string TargetSchema { get; set; } = string.Empty;

    [JsonPropertyName("schemaVersion")]
    public string SchemaVersion { get; set; } = "1.0";

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>
    /// "DRAFT" or "STABLE"
    /// </summary>
    [JsonPropertyName("maturity")]
    public string Maturity { get; set; } = "DRAFT";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("ingestEmailAttachments")]
    public bool IngestEmailAttachments { get; set; } = true;

    [JsonPropertyName("autoClassifyEligible")]
    public bool AutoClassifyEligible { get; set; } = true;

    [JsonPropertyName("validatorVersion")]
    public string ValidatorVersion { get; set; } = "2.0";

    [JsonPropertyName("modelProfileOverride")]
    public string? ModelProfileOverride { get; set; }

    [JsonPropertyName("validatorPlugin")]
    public string? ValidatorPlugin { get; set; }

    [JsonPropertyName("projectionPlugin")]
    public string? ProjectionPlugin { get; set; }

    [JsonPropertyName("header")]
    public HeaderSpec Header { get; set; } = new();

    [JsonPropertyName("childGroups")]
    public List<ChildGroupSpec> ChildGroups { get; set; } = new();

    public IEnumerable<string> GetAllRootFieldKeys()
    {
        foreach (var f in Header.Fields)
        {
            yield return f.Key;
        }
        foreach (var g in ChildGroups)
        {
            yield return g.Key;
        }
    }
}

public sealed class HeaderSpec
{
    [JsonPropertyName("targetTable")]
    public string? TargetTable { get; set; }

    [JsonPropertyName("primaryKey")]
    public PrimaryKeySpec? PrimaryKey { get; set; }

    [JsonPropertyName("idempotencyColumn")]
    public string? IdempotencyColumn { get; set; }

    [JsonPropertyName("constantColumns")]
    public Dictionary<string, string> ConstantColumns { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("fields")]
    public List<FieldSpec> Fields { get; set; } = new();

    [JsonPropertyName("headerRules")]
    public List<DeclarativeRuleSpec> HeaderRules { get; set; } = new();
}

public sealed class PrimaryKeySpec
{
    [JsonPropertyName("column")]
    public string Column { get; set; } = "id";

    /// <summary>
    /// "AUTO_INCREMENT", "DOC_ID", or "FIELD"
    /// </summary>
    [JsonPropertyName("strategy")]
    public string Strategy { get; set; } = "AUTO_INCREMENT";

    [JsonPropertyName("sourceFieldKey")]
    public string? SourceFieldKey { get; set; }
}

public sealed class ChildGroupSpec
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("targetTable")]
    public string? TargetTable { get; set; }

    [JsonPropertyName("foreignKeyColumn")]
    public string? ForeignKeyColumn { get; set; }

    /// <summary>
    /// "HEADER_PK" or "DOC_ID"
    /// </summary>
    [JsonPropertyName("parentKeySource")]
    public string ParentKeySource { get; set; } = "HEADER_PK";

    [JsonPropertyName("lineNoColumn")]
    public string? LineNoColumn { get; set; }

    [JsonPropertyName("constantColumns")]
    public Dictionary<string, string> ConstantColumns { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("required")]
    public bool Required { get; set; }

    [JsonPropertyName("fields")]
    public List<FieldSpec> Fields { get; set; } = new();

    [JsonPropertyName("rowRules")]
    public List<DeclarativeRuleSpec> RowRules { get; set; } = new();
}

public sealed class FieldSpec
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>
    /// Built-in types: "string", "number", "date", "enum", "weight_kg", "dimension_cm", "temperature_c", "master_data:&lt;dictionary&gt;"
    /// </summary>
    [JsonPropertyName("dataType")]
    public string DataType { get; set; } = "string";

    [JsonPropertyName("required")]
    public bool Required { get; set; }

    [JsonPropertyName("regex")]
    public string? Regex { get; set; }

    [JsonPropertyName("allowedValues")]
    public List<string>? AllowedValues { get; set; }

    [JsonPropertyName("minValue")]
    public double? MinValue { get; set; }

    [JsonPropertyName("maxValue")]
    public double? MaxValue { get; set; }

    [JsonPropertyName("column")]
    public string? Column { get; set; }

    [JsonPropertyName("rawColumn")]
    public string? RawColumn { get; set; }

    [JsonPropertyName("requiresInternalMapping")]
    public bool RequiresInternalMapping { get; set; }

    [JsonPropertyName("internalMappingNote")]
    public string? InternalMappingNote { get; set; }
}

public sealed class DeclarativeRuleSpec
{
    /// <summary>
    /// Supported types: "LTE", "GTE", "LT", "GT", "NEQ", "REQUIRED_WHEN", "UNIQUE"
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("left")]
    public string? Left { get; set; }

    [JsonPropertyName("right")]
    public string? Right { get; set; }

    [JsonPropertyName("field")]
    public string? Field { get; set; }

    [JsonPropertyName("whenField")]
    public string? WhenField { get; set; }

    [JsonPropertyName("whenEquals")]
    public string? WhenEquals { get; set; }

    [JsonPropertyName("whenValues")]
    public List<string>? WhenValues { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    /// <summary>
    /// "BLOCKING_ERROR" (default) or "WARNING"
    /// </summary>
    [JsonPropertyName("severity")]
    public string Severity { get; set; } = "BLOCKING_ERROR";
}

public interface ISchemaRegistry
{
    string RegistryVersion { get; }
    IReadOnlyList<DocumentSchemaSpec> ListSchemas(bool includeDisabled = false);
    DocumentSchemaSpec? GetSpec(string targetSchema, string? schemaVersion = null);
    bool IsSupported(string targetSchema, string? schemaVersion = null);
    string? ResolvePackDirectory(string targetSchema);
    IReadOnlyList<SchemaLoadError> GetLoadErrors();
}
