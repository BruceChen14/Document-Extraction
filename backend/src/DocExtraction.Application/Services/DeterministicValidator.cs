using System.Text.Json;
using System.Text.RegularExpressions;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Validation;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Services;

/// <summary>
/// V2 Spec-Driven Deterministic Validation Engine:
/// - Layer 1-4 (Shared Core): JSON schema structure, 4-state status consistency, Evidence Integrity & Row Alignment, Required fields.
/// - Layer 5a (Built-in Declarative Bricks): regex, enum, number, date, weight_kg, dimension_cm, temperature_c, master_data:*, min/max, LTE/GTE/LT/GT/NEQ/REQUIRED_WHEN/UNIQUE.
/// - Layer 5b-6 (Optional Plugin): Keyed IDocumentTypeValidator (e.g. "si_v1" for ISO 6346 & SI cross-field rules).
/// </summary>
public class DeterministicValidator : IDeterministicValidator
{
    private static readonly HashSet<string> AllowedFieldProperties = new(StringComparer.Ordinal)
    {
        "rawValue", "status", "evidence", "origin"
    };

    private static readonly HashSet<string> AllowedChildGroupWrapperProperties = new(StringComparer.Ordinal)
    {
        "status", "items", "evidence", "origin"
    };

    private static readonly HashSet<string> ValidStatuses = new(StringComparer.Ordinal)
    {
        "PRESENT", "NOT_FOUND", "UNREADABLE", "AMBIGUOUS"
    };

    private static readonly JsonSerializerOptions PrettyCamelCaseOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly IMasterDataService _masterDataService;
    private readonly IExtractionConfigProvider _configProvider;
    private readonly ISchemaRegistry? _schemaRegistry;
    private readonly Dictionary<string, IDocumentTypeValidator> _plugins;

    public DeterministicValidator(
        IMasterDataService masterDataService,
        IExtractionConfigProvider configProvider,
        ISchemaRegistry? schemaRegistry = null,
        IEnumerable<IDocumentTypeValidator>? typeValidators = null)
    {
        _masterDataService = masterDataService;
        _configProvider = configProvider;
        _schemaRegistry = schemaRegistry;

        var pluginList = typeValidators?.ToList() ?? new List<IDocumentTypeValidator> { new SiV1Validator() };
        if (!pluginList.Any(p => string.Equals(p.PluginKey, SiV1Validator.Key, StringComparison.OrdinalIgnoreCase)))
        {
            pluginList.Add(new SiV1Validator());
        }
        _plugins = pluginList.ToDictionary(p => p.PluginKey, StringComparer.OrdinalIgnoreCase);
    }

    public ValidationResult Validate(
        string draftOrReviewJson,
        DocumentRepresentationDto representation,
        string expectedSchema,
        string expectedSchemaVersion,
        SiV1ValidationRulesConfig? rulesOverride = null,
        bool allowManualOrigin = false)
    {
        var spec = ResolveSpec(expectedSchema, expectedSchemaVersion);
        if (spec == null)
        {
            return new ValidationResult
            {
                ValidatorVersion = "2.0",
                Issues = new List<ValidationIssue>
                {
                    new()
                    {
                        ErrorCode = "SCHEMA_VALIDATION_FAILED",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = "$.schema",
                        RawValue = expectedSchema,
                        Message = $"No schema specification found for '{expectedSchema}' v{expectedSchemaVersion}."
                    }
                }
            };
        }

        // Preserve SI_V1 rules.json override support for V1 compatibility
        SiV1ValidationRulesConfig? siRules = null;
        if (string.Equals(spec.ValidatorPlugin, SiV1Validator.Key, StringComparison.OrdinalIgnoreCase))
        {
            siRules = rulesOverride ?? SiV1Validator.LoadRules(_configProvider, spec.TargetSchema);
        }

        var validatorVersion = siRules?.ValidatorVersion ?? (string.IsNullOrWhiteSpace(spec.ValidatorVersion) ? "2.0" : spec.ValidatorVersion);
        var result = new ValidationResult
        {
            ValidatorVersion = validatorVersion
        };

        // ============================================================
        // LAYER 1: JSON / Spec Structure Validation
        // ============================================================
        JsonDocument jsonDoc;
        try
        {
            jsonDoc = JsonDocument.Parse(draftOrReviewJson);
        }
        catch (JsonException ex)
        {
            result.Issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "$",
                Message = $"Draft JSON is not valid JSON: {ex.Message}"
            });
            return result;
        }

        using (jsonDoc)
        {
            var root = jsonDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                result.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "$",
                    Message = "Root JSON element must be an object."
                });
                return result;
            }

            var allowedRootProperties = new HashSet<string>(StringComparer.Ordinal) { "schema", "schemaVersion" };
            foreach (var f in spec.Header.Fields) allowedRootProperties.Add(f.Key);
            foreach (var g in spec.ChildGroups) allowedRootProperties.Add(g.Key);

            foreach (var prop in root.EnumerateObject())
            {
                if (!allowedRootProperties.Contains(prop.Name))
                {
                    result.Issues.Add(new ValidationIssue
                    {
                        ErrorCode = "SCHEMA_VALIDATION_FAILED",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = $"$.{prop.Name}",
                        Message = $"Unexpected unknown root property '{prop.Name}'."
                    });
                }
            }

            var actualSchema = root.TryGetProperty("schema", out var schEl) && schEl.ValueKind == JsonValueKind.String
                ? schEl.GetString()
                : null;
            var actualVer = root.TryGetProperty("schemaVersion", out var verEl) && verEl.ValueKind == JsonValueKind.String
                ? verEl.GetString()
                : null;

            if (!string.Equals(actualSchema, expectedSchema, StringComparison.Ordinal))
            {
                result.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "$.schema",
                    RawValue = actualSchema,
                    Message = $"Schema mismatch: expected '{expectedSchema}', got '{actualSchema ?? "null"}'."
                });
            }

            static string NormalizeVersion(string? v) => v?.Trim() == "1" ? "1.0" : (v?.Trim() ?? "");

            if (!string.Equals(NormalizeVersion(actualVer), NormalizeVersion(expectedSchemaVersion), StringComparison.Ordinal))
            {
                result.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "$.schemaVersion",
                    RawValue = actualVer,
                    Message = $"SchemaVersion mismatch: expected '{expectedSchemaVersion}', got '{actualVer ?? "null"}'."
                });
            }

            var blockIndex = EvidenceIntegrityValidator.BuildBlockIndex(representation);
            HashSet<string>? overrideRequiredSet = siRules != null
                ? new HashSet<string>(siRules.RequiredFields, StringComparer.OrdinalIgnoreCase)
                : null;

            var normalizedData = new Dictionary<string, object?>(StringComparer.Ordinal);
            var headerRawValues = new Dictionary<string, string?>(StringComparer.Ordinal);
            var headerStatuses = new Dictionary<string, string>(StringComparer.Ordinal);
            var headerNumericValues = new Dictionary<string, double?>(StringComparer.Ordinal);
            var normalizedChildGroups = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal);
            var childNumericValues = new Dictionary<string, List<Dictionary<string, double?>>>(StringComparer.Ordinal);
            var provenanceMap = new Dictionary<string, FieldProvenance>(StringComparer.Ordinal);

            // ============================================================
            // LAYERS 2, 3, 4, 5a: Header Scalar Fields (Spec-Driven)
            // ============================================================
            foreach (var fieldSpec in spec.Header.Fields)
            {
                var isRequired = overrideRequiredSet != null
                    ? overrideRequiredSet.Contains(fieldSpec.Key)
                    : fieldSpec.Required;

                var scalar = ValidateScalarField(
                    root,
                    fieldSpec.Key,
                    isRequired,
                    blockIndex,
                    allowManualOrigin,
                    result.Issues,
                    provenanceMap);

                headerStatuses[fieldSpec.Key] = scalar.Status;
                headerRawValues[fieldSpec.Key] = scalar.RawValue;

                ApplyFieldTypeNormalization(
                    fieldSpec,
                    fieldSpec.Key,
                    scalar.Status,
                    scalar.RawValue,
                    normalizedData,
                    headerNumericValues,
                    result.Issues);
            }

            // Evaluate Declarative Header Rules (Layer 5a)
            EvaluateDeclarativeRules(
                spec.Header.HeaderRules,
                pathPrefix: "",
                statuses: headerStatuses,
                rawValues: headerRawValues,
                normalizedValues: normalizedData,
                numericValues: headerNumericValues,
                issues: result.Issues);

            // ============================================================
            // LAYERS 2, 3, 4, 5a: Child Groups (Repeating Tables)
            // ============================================================
            foreach (var groupSpec in spec.ChildGroups)
            {
                var isRequired = overrideRequiredSet != null
                    ? overrideRequiredSet.Contains(groupSpec.Key)
                    : groupSpec.Required;

                var (rows, rowNums) = ValidateChildGroup(
                    root,
                    groupSpec,
                    isRequired,
                    blockIndex,
                    allowManualOrigin,
                    result.Issues,
                    provenanceMap);

                normalizedChildGroups[groupSpec.Key] = rows;
                childNumericValues[groupSpec.Key] = rowNums;
                normalizedData[groupSpec.Key] = rows;
            }

            // ============================================================
            // LAYERS 5b-6: Optional Document-Type Validator Plugin
            // ============================================================
            if (!string.IsNullOrWhiteSpace(spec.ValidatorPlugin) &&
                _plugins.TryGetValue(spec.ValidatorPlugin.Trim(), out var plugin))
            {
                var pluginCtx = new DocumentTypeValidationContext
                {
                    Spec = spec,
                    Representation = representation,
                    DraftRoot = root,
                    NormalizedData = normalizedData,
                    HeaderNumericValues = headerNumericValues,
                    NormalizedChildGroups = normalizedChildGroups,
                    ChildNumericValues = childNumericValues,
                    Issues = result.Issues,
                    MasterDataService = _masterDataService,
                    ConfigProvider = _configProvider,
                    RulesOverride = siRules
                };
                plugin.Validate(pluginCtx);
            }

            var finalEnvelope = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["schema"] = expectedSchema,
                ["schemaVersion"] = expectedSchemaVersion,
                ["validatorVersion"] = validatorVersion,
                ["data"] = normalizedData,
                ["provenance"] = provenanceMap
            };

            result.NormalizedFinalJson = JsonSerializer.Serialize(finalEnvelope, PrettyCamelCaseOptions);
        }

        return result;
    }

    private (List<Dictionary<string, object?>> Rows, List<Dictionary<string, double?>> RowNumerics) ValidateChildGroup(
        JsonElement root,
        ChildGroupSpec groupSpec,
        bool isRequired,
        Dictionary<string, (DocumentBlockDto Block, int? PageNum)> blockIndex,
        bool allowManualOrigin,
        List<ValidationIssue> issues,
        Dictionary<string, FieldProvenance> provenanceMap)
    {
        var outputRows = new List<Dictionary<string, object?>>();
        var outputRowNums = new List<Dictionary<string, double?>>();

        if (!root.TryGetProperty(groupSpec.Key, out var groupEl) || groupEl.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = groupSpec.Key,
                Message = $"Required '{groupSpec.Key}' object is missing."
            });
            return (outputRows, outputRowNums);
        }

        foreach (var prop in groupEl.EnumerateObject())
        {
            if (!AllowedChildGroupWrapperProperties.Contains(prop.Name))
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = $"{groupSpec.Key}.{prop.Name}",
                    Message = $"Unknown property '{prop.Name}' in '{groupSpec.Key}'."
                });
            }
        }

        var status = groupEl.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String
            ? stEl.GetString() ?? ""
            : "";

        if (!ValidStatuses.Contains(status))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = groupSpec.Key,
                Message = $"Invalid status '{status}' for '{groupSpec.Key}'."
            });
            return (outputRows, outputRowNums);
        }

        if (!groupEl.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = $"{groupSpec.Key}.items",
                Message = $"'{groupSpec.Key}.items' must be a JSON array."
            });
            return (outputRows, outputRowNums);
        }

        var itemCount = itemsEl.GetArrayLength();

        if (status == "PRESENT" && itemCount == 0)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "INVALID_FIELD_STATUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = groupSpec.Key,
                Message = $"'{groupSpec.Key}' has status PRESENT but items array is empty."
            });
        }
        else if (status == "NOT_FOUND" && itemCount > 0)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "INVALID_FIELD_STATUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = groupSpec.Key,
                Message = $"'{groupSpec.Key}' has status NOT_FOUND but items array is non-empty."
            });
        }
        else if (status is "AMBIGUOUS" or "UNREADABLE")
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = status == "AMBIGUOUS" ? "FIELD_AMBIGUOUS" : "FIELD_UNREADABLE",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = groupSpec.Key,
                Message = $"'{groupSpec.Key}' has status {status} and requires human review."
            });
        }

        if (isRequired && (status != "PRESENT" || itemCount == 0))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "MISSING_REQUIRED_FIELD",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = groupSpec.Key,
                Message = $"At least one item in '{groupSpec.Key}' is required."
            });
        }

        var allowedItemProps = new HashSet<string>(groupSpec.Fields.Select(f => f.Key), StringComparer.Ordinal);
        int idx = 0;

        foreach (var itemEl in itemsEl.EnumerateArray())
        {
            var itemPath = $"{groupSpec.Key}.items[{idx}]";
            if (itemEl.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = itemPath,
                    Message = $"Item at index {idx} in '{groupSpec.Key}' must be an object."
                });
                idx++;
                continue;
            }

            foreach (var prop in itemEl.EnumerateObject())
            {
                if (!allowedItemProps.Contains(prop.Name))
                {
                    issues.Add(new ValidationIssue
                    {
                        ErrorCode = "SCHEMA_VALIDATION_FAILED",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = $"{itemPath}.{prop.Name}",
                        Message = $"Unknown property '{prop.Name}' in '{groupSpec.Key}' item."
                    });
                }
            }

            var rowNormalized = new Dictionary<string, object?>(StringComparer.Ordinal);
            var rowNumerics = new Dictionary<string, double?>(StringComparer.Ordinal);
            var rowStatuses = new Dictionary<string, string>(StringComparer.Ordinal);
            var rowRaws = new Dictionary<string, string?>(StringComparer.Ordinal);
            var rowMatchedBlocks = new List<DocumentBlockDto>();

            foreach (var subField in groupSpec.Fields)
            {
                var subPath = $"{itemPath}.{subField.Key}";
                var scalar = ValidateScalarField(
                    itemEl,
                    subField.Key,
                    subField.Required,
                    blockIndex,
                    allowManualOrigin,
                    issues,
                    provenanceMap,
                    subPath);

                rowStatuses[subField.Key] = scalar.Status;
                rowRaws[subField.Key] = scalar.RawValue;
                if (scalar.Outcome?.MatchedBlocks != null)
                {
                    rowMatchedBlocks.AddRange(scalar.Outcome.MatchedBlocks);
                }

                ApplyFieldTypeNormalization(
                    subField,
                    subPath,
                    scalar.Status,
                    scalar.RawValue,
                    rowNormalized,
                    rowNumerics,
                    issues);
            }

            // Layer 3 #6: Generic same-table row alignment check across all fields in this row
            EvidenceIntegrityValidator.ValidateRowAlignment(groupSpec.Key, idx, rowMatchedBlocks, issues);

            // Layer 5a: Declarative Row Rules (LTE, GTE, LT, GT, NEQ, REQUIRED_WHEN)
            EvaluateDeclarativeRules(
                groupSpec.RowRules,
                pathPrefix: $"{itemPath}.",
                statuses: rowStatuses,
                rawValues: rowRaws,
                normalizedValues: rowNormalized,
                numericValues: rowNumerics,
                issues: issues);

            outputRows.Add(rowNormalized);
            outputRowNums.Add(rowNumerics);
            idx++;
        }

        // Group-level UNIQUE rules across items
        foreach (var rule in groupSpec.RowRules.Where(r => string.Equals(r.Type, "UNIQUE", StringComparison.OrdinalIgnoreCase)))
        {
            var fieldKey = rule.Field ?? rule.Left;
            if (string.IsNullOrWhiteSpace(fieldKey)) continue;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < outputRows.Count; i++)
            {
                var val = outputRows[i].TryGetValue(fieldKey, out var obj) ? obj?.ToString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(val)) continue;
                if (!seen.Add(val))
                {
                    issues.Add(new ValidationIssue
                    {
                        ErrorCode = "CROSS_FIELD_MISMATCH",
                        Severity = ParseSeverity(rule.Severity),
                        FieldPath = $"{groupSpec.Key}.items[{i}].{fieldKey}",
                        RawValue = val,
                        Message = rule.Message ?? $"Duplicate value '{val}' detected in '{groupSpec.Key}.{fieldKey}'."
                    });
                }
            }
        }

        return (outputRows, outputRowNums);
    }

    private void ApplyFieldTypeNormalization(
        FieldSpec fieldSpec,
        string fieldPath,
        string status,
        string? rawValue,
        Dictionary<string, object?> targetDict,
        Dictionary<string, double?> numericDict,
        List<ValidationIssue> issues)
    {
        var dataType = (fieldSpec.DataType ?? "string").Trim().ToLowerInvariant();

        if (status != "PRESENT" || string.IsNullOrWhiteSpace(rawValue))
        {
            // Ensure stable keys in normalized payload
            if (dataType == "weight_kg")
            {
                targetDict[$"{fieldSpec.Key}Kg"] = null;
                targetDict[$"{fieldSpec.Key}Raw"] = null;
            }
            else if (dataType == "dimension_cm")
            {
                targetDict[$"{fieldSpec.Key}Cm"] = null;
                targetDict[$"{fieldSpec.Key}Raw"] = null;
            }
            else if (dataType == "temperature_c")
            {
                targetDict[$"{fieldSpec.Key}C"] = null;
                targetDict[$"{fieldSpec.Key}Raw"] = null;
            }
            else if (dataType.StartsWith("master_data:", StringComparison.Ordinal) && dataType != "master_data:ports")
            {
                targetDict[fieldSpec.Key] = null;
                targetDict[$"{fieldSpec.Key}Raw"] = null;
            }
            else
            {
                targetDict[fieldSpec.Key] = null;
            }
            numericDict[fieldSpec.Key] = null;
            return;
        }

        var trimmed = rawValue.Trim();

        // Declarative Regex constraint (applies to any field when configured)
        if (!string.IsNullOrWhiteSpace(fieldSpec.Regex))
        {
            if (!Regex.IsMatch(trimmed, fieldSpec.Regex, RegexOptions.IgnoreCase))
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = trimmed,
                    Message = $"{fieldSpec.Label} '{trimmed}' does not match required pattern '{fieldSpec.Regex}'."
                });
            }
        }

        if (dataType == "weight_kg")
        {
            targetDict[$"{fieldSpec.Key}Raw"] = trimmed;
            var wt = WeightParser.Parse(trimmed);
            if (wt.Success && wt.WeightKg.HasValue)
            {
                targetDict[$"{fieldSpec.Key}Kg"] = wt.WeightKg.Value;
                numericDict[fieldSpec.Key] = wt.WeightKg.Value;
                CheckNumericBounds(fieldSpec, fieldPath, trimmed, wt.WeightKg.Value, issues);
            }
            else
            {
                targetDict[$"{fieldSpec.Key}Kg"] = null;
                numericDict[fieldSpec.Key] = null;
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = trimmed,
                    Message = wt.ErrorMessage ?? $"Invalid weight value '{trimmed}'."
                });
            }
        }
        else if (dataType == "dimension_cm")
        {
            targetDict[$"{fieldSpec.Key}Raw"] = trimmed;
            var dim = BuiltInValueParsers.ParseDimensionCm(trimmed);
            if (dim.Success && dim.Value.HasValue)
            {
                targetDict[$"{fieldSpec.Key}Cm"] = dim.Value.Value;
                numericDict[fieldSpec.Key] = dim.Value.Value;
                CheckNumericBounds(fieldSpec, fieldPath, trimmed, dim.Value.Value, issues);
            }
            else
            {
                targetDict[$"{fieldSpec.Key}Cm"] = null;
                numericDict[fieldSpec.Key] = null;
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = trimmed,
                    Message = dim.ErrorMessage ?? $"Invalid dimension value '{trimmed}'."
                });
            }
        }
        else if (dataType == "temperature_c")
        {
            targetDict[$"{fieldSpec.Key}Raw"] = trimmed;
            var temp = BuiltInValueParsers.ParseTemperatureC(trimmed);
            if (temp.Success && temp.Value.HasValue)
            {
                targetDict[$"{fieldSpec.Key}C"] = temp.Value.Value;
                numericDict[fieldSpec.Key] = temp.Value.Value;
                CheckNumericBounds(fieldSpec, fieldPath, trimmed, temp.Value.Value, issues);
            }
            else
            {
                targetDict[$"{fieldSpec.Key}C"] = null;
                numericDict[fieldSpec.Key] = null;
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = trimmed,
                    Message = temp.ErrorMessage ?? $"Invalid temperature value '{trimmed}'."
                });
            }
        }
        else if (dataType == "number")
        {
            var num = BuiltInValueParsers.ParseNumber(trimmed);
            if (num.Success && num.Value.HasValue)
            {
                targetDict[fieldSpec.Key] = num.Value.Value;
                numericDict[fieldSpec.Key] = num.Value.Value;
                CheckNumericBounds(fieldSpec, fieldPath, trimmed, num.Value.Value, issues);
            }
            else
            {
                targetDict[fieldSpec.Key] = null;
                numericDict[fieldSpec.Key] = null;
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = trimmed,
                    Message = num.ErrorMessage ?? $"Invalid numeric value '{trimmed}'."
                });
            }
        }
        else if (dataType == "date")
        {
            var dt = BuiltInValueParsers.ParseDate(trimmed);
            if (dt.Success && !string.IsNullOrWhiteSpace(dt.IsoDate))
            {
                targetDict[fieldSpec.Key] = dt.IsoDate;
            }
            else
            {
                targetDict[fieldSpec.Key] = null;
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = trimmed,
                    Message = dt.ErrorMessage ?? $"Invalid date value '{trimmed}'."
                });
            }
            numericDict[fieldSpec.Key] = null;
        }
        else if (dataType == "enum")
        {
            var allowed = fieldSpec.AllowedValues ?? new List<string>();
            var matched = allowed.FirstOrDefault(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase));
            if (matched != null)
            {
                targetDict[fieldSpec.Key] = matched;
            }
            else
            {
                targetDict[fieldSpec.Key] = trimmed;
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = trimmed,
                    Message = $"{fieldSpec.Label} '{trimmed}' is not in allowed values [{string.Join(", ", allowed)}]."
                });
            }
            numericDict[fieldSpec.Key] = null;
        }
        else if (dataType == "master_data:ports")
        {
            var lookup = _masterDataService.LookupPort(trimmed);
            targetDict[fieldSpec.Key] = new NormalizedPortDto
            {
                RawValue = trimmed,
                Unlocode = lookup.Found && !lookup.IsAmbiguous ? lookup.NormalizedCode : null
            };
            RecordMasterDataIssue(fieldPath, trimmed, fieldSpec.Label, lookup, issues);
            numericDict[fieldSpec.Key] = null;
        }
        else if (dataType.StartsWith("master_data:", StringComparison.Ordinal))
        {
            var dictName = dataType["master_data:".Length..];
            var lookup = _masterDataService.Lookup(dictName, trimmed);
            targetDict[$"{fieldSpec.Key}Raw"] = trimmed;
            targetDict[fieldSpec.Key] = lookup.Found && !lookup.IsAmbiguous ? lookup.NormalizedCode : null;
            RecordMasterDataIssue(fieldPath, trimmed, fieldSpec.Label, lookup, issues);
            numericDict[fieldSpec.Key] = null;
        }
        else
        {
            // Default: string
            targetDict[fieldSpec.Key] = trimmed;
            numericDict[fieldSpec.Key] = null;
        }
    }

    private static void CheckNumericBounds(
        FieldSpec fieldSpec,
        string fieldPath,
        string rawValue,
        double value,
        List<ValidationIssue> issues)
    {
        if (fieldSpec.MinValue.HasValue && value < fieldSpec.MinValue.Value)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "CROSS_FIELD_MISMATCH",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                RawValue = rawValue,
                Message = $"{fieldSpec.Label} ({value}) is below minimum allowed value {fieldSpec.MinValue.Value}."
            });
        }

        if (fieldSpec.MaxValue.HasValue && value > fieldSpec.MaxValue.Value)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "CROSS_FIELD_MISMATCH",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                RawValue = rawValue,
                Message = $"{fieldSpec.Label} ({value}) exceeds maximum allowed value {fieldSpec.MaxValue.Value}."
            });
        }
    }

    private static void EvaluateDeclarativeRules(
        IReadOnlyList<DeclarativeRuleSpec> rules,
        string pathPrefix,
        Dictionary<string, string> statuses,
        Dictionary<string, string?> rawValues,
        Dictionary<string, object?> normalizedValues,
        Dictionary<string, double?> numericValues,
        List<ValidationIssue> issues)
    {
        foreach (var rule in rules)
        {
            var type = (rule.Type ?? "").Trim().ToUpperInvariant();
            var severity = ParseSeverity(rule.Severity);

            if (type is "LTE" or "GTE" or "LT" or "GT")
            {
                if (string.IsNullOrWhiteSpace(rule.Left) || string.IsNullOrWhiteSpace(rule.Right)) continue;
                if (!numericValues.TryGetValue(rule.Left, out var leftVal) || !leftVal.HasValue) continue;
                if (!numericValues.TryGetValue(rule.Right, out var rightVal) || !rightVal.HasValue) continue;

                var ok = type switch
                {
                    "LTE" => leftVal.Value <= rightVal.Value + 0.0001,
                    "GTE" => leftVal.Value >= rightVal.Value - 0.0001,
                    "LT" => leftVal.Value < rightVal.Value,
                    "GT" => leftVal.Value > rightVal.Value,
                    _ => true
                };

                if (!ok)
                {
                    issues.Add(new ValidationIssue
                    {
                        ErrorCode = "CROSS_FIELD_MISMATCH",
                        Severity = severity,
                        FieldPath = $"{pathPrefix}{rule.Left}",
                        RawValue = rawValues.GetValueOrDefault(rule.Left),
                        Message = rule.Message ?? $"Rule {type} failed: {rule.Left} ({leftVal.Value}) vs {rule.Right} ({rightVal.Value})."
                    });
                }
            }
            else if (type == "NEQ")
            {
                if (string.IsNullOrWhiteSpace(rule.Left) || string.IsNullOrWhiteSpace(rule.Right)) continue;
                var lv = ExtractComparableString(normalizedValues, rawValues, rule.Left);
                var rv = ExtractComparableString(normalizedValues, rawValues, rule.Right);
                if (!string.IsNullOrWhiteSpace(lv) && !string.IsNullOrWhiteSpace(rv) &&
                    string.Equals(lv, rv, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue
                    {
                        ErrorCode = "CROSS_FIELD_MISMATCH",
                        Severity = severity,
                        FieldPath = $"{pathPrefix}{rule.Right}",
                        RawValue = rawValues.GetValueOrDefault(rule.Right),
                        Message = rule.Message ?? $"'{rule.Left}' and '{rule.Right}' must not have the same value ('{lv}')."
                    });
                }
            }
            else if (type == "REQUIRED_WHEN")
            {
                if (string.IsNullOrWhiteSpace(rule.Field) || string.IsNullOrWhiteSpace(rule.WhenField)) continue;
                var triggerVal = ExtractComparableString(normalizedValues, rawValues, rule.WhenField);
                if (string.IsNullOrWhiteSpace(triggerVal)) continue;

                var matched = false;
                if (!string.IsNullOrWhiteSpace(rule.WhenEquals) &&
                    string.Equals(triggerVal, rule.WhenEquals.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                }
                else if (rule.WhenValues != null &&
                         rule.WhenValues.Any(v => string.Equals(triggerVal, v.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    matched = true;
                }

                if (matched)
                {
                    var targetStatus = statuses.GetValueOrDefault(rule.Field);
                    if (!string.Equals(targetStatus, "PRESENT", StringComparison.Ordinal))
                    {
                        issues.Add(new ValidationIssue
                        {
                            ErrorCode = "MISSING_REQUIRED_FIELD",
                            Severity = severity,
                            FieldPath = $"{pathPrefix}{rule.Field}",
                            Message = rule.Message ?? $"Field '{rule.Field}' is required when '{rule.WhenField}' is '{triggerVal}'."
                        });
                    }
                }
            }
        }
    }

    private static string? ExtractComparableString(
        Dictionary<string, object?> normalizedValues,
        Dictionary<string, string?> rawValues,
        string key)
    {
        if (normalizedValues.TryGetValue(key, out var obj) && obj != null)
        {
            if (obj is NormalizedPortDto port)
            {
                return port.Unlocode ?? port.RawValue;
            }
            return obj.ToString()?.Trim();
        }
        return rawValues.GetValueOrDefault(key)?.Trim();
    }

    private static ValidationSeverity ParseSeverity(string? severity)
    {
        return string.Equals(severity, "WARNING", StringComparison.OrdinalIgnoreCase)
            ? ValidationSeverity.WARNING
            : ValidationSeverity.BLOCKING_ERROR;
    }

    private (string Status, string? RawValue, EvidenceValidationOutcome? Outcome) ValidateScalarField(
        JsonElement parent,
        string fieldName,
        bool isRequired,
        Dictionary<string, (DocumentBlockDto Block, int? PageNum)> blockIndex,
        bool allowManualOrigin,
        List<ValidationIssue> issues,
        Dictionary<string, FieldProvenance> provenanceMap,
        string? customFieldPath = null)
    {
        var fieldPath = customFieldPath ?? fieldName;

        if (!parent.TryGetProperty(fieldName, out var fieldEl) || fieldEl.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Required field object '{fieldPath}' is missing or not an object."
            });
            return ("MISSING", null, null);
        }

        foreach (var prop in fieldEl.EnumerateObject())
        {
            if (!AllowedFieldProperties.Contains(prop.Name))
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = $"{fieldPath}.{prop.Name}",
                    Message = $"Unknown property '{prop.Name}' in field '{fieldPath}'."
                });
            }
        }

        var status = fieldEl.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String
            ? stEl.GetString() ?? ""
            : "";

        if (!ValidStatuses.Contains(status))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Invalid status '{status}' for field '{fieldPath}'."
            });
            return ("INVALID", null, null);
        }

        string? rawValue = null;
        if (!fieldEl.TryGetProperty("rawValue", out var rawEl))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Missing 'rawValue' property in field '{fieldPath}'."
            });
        }
        else if (rawEl.ValueKind == JsonValueKind.String)
        {
            rawValue = rawEl.GetString();
        }
        else if (rawEl.ValueKind != JsonValueKind.Null)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Field '{fieldPath}.rawValue' must be string or null."
            });
        }

        string? origin = fieldEl.TryGetProperty("origin", out var origEl) && origEl.ValueKind == JsonValueKind.String
            ? origEl.GetString()
            : "MODEL";

        var evidenceList = ParseEvidenceArray(fieldEl, fieldPath, issues);

        // Layer 2: Status Consistency
        if (status == "PRESENT" && string.IsNullOrWhiteSpace(rawValue))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "INVALID_FIELD_STATUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Field '{fieldPath}' has status PRESENT but rawValue is null or blank."
            });
        }
        else if (status == "NOT_FOUND")
        {
            if (rawValue != null)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FIELD_STATUS",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = rawValue,
                    Message = $"Field '{fieldPath}' has status NOT_FOUND but rawValue is non-null."
                });
            }
            if (evidenceList.Count > 0)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FIELD_STATUS",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    Message = $"Field '{fieldPath}' has status NOT_FOUND but evidence is non-empty."
                });
            }
        }
        else if (status == "UNREADABLE")
        {
            if (rawValue != null)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FIELD_STATUS",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = rawValue,
                    Message = $"Field '{fieldPath}' has status UNREADABLE but rawValue is non-null."
                });
            }
            issues.Add(new ValidationIssue
            {
                ErrorCode = "FIELD_UNREADABLE",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Field '{fieldPath}' was marked UNREADABLE and requires human review."
            });
        }
        else if (status == "AMBIGUOUS")
        {
            if (rawValue != null)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FIELD_STATUS",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = rawValue,
                    Message = $"Field '{fieldPath}' has status AMBIGUOUS and must not select a single rawValue."
                });
            }
            issues.Add(new ValidationIssue
            {
                ErrorCode = "FIELD_AMBIGUOUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Field '{fieldPath}' is AMBIGUOUS and requires human resolution."
            });
        }

        // Layer 3: Evidence Integrity
        var outcome = EvidenceIntegrityValidator.ValidateFieldEvidence(
            fieldPath, status, rawValue, origin, evidenceList, blockIndex, allowManualOrigin, issues);

        // Layer 4: Required Field check
        if (isRequired && status != "PRESENT")
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "MISSING_REQUIRED_FIELD",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Required field '{fieldPath}' is missing (status={status})."
            });
        }

        if (status == "PRESENT")
        {
            provenanceMap[fieldPath] = new FieldProvenance
            {
                Origin = outcome.Origin,
                RawValue = rawValue,
                Evidence = outcome.ProvenanceItems
            };
        }

        return (status, rawValue, outcome);
    }

    private static void RecordMasterDataIssue(
        string fieldPath,
        string rawValue,
        string label,
        MasterDataLookupResult lookup,
        List<ValidationIssue> issues)
    {
        if (lookup.IsAmbiguous)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "MASTER_DATA_AMBIGUOUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                RawValue = rawValue,
                Message = $"{label} '{rawValue}' matched multiple master data candidates: {string.Join(", ", lookup.CandidateCodes)}."
            });
        }
        else if (!lookup.Found)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "MASTER_DATA_NOT_FOUND",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                RawValue = rawValue,
                Message = $"{label} '{rawValue}' was not found in master data."
            });
        }
    }

    private static List<(string? BlockId, string? Quote, int? Page, List<double>? Bbox)> ParseEvidenceArray(
        JsonElement fieldEl,
        string fieldPath,
        List<ValidationIssue> issues)
    {
        var list = new List<(string?, string?, int?, List<double>?)>();

        if (!fieldEl.TryGetProperty("evidence", out var evEl) || evEl.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = $"{fieldPath}.evidence",
                Message = $"Field '{fieldPath}.evidence' must be a JSON array."
            });
            return list;
        }

        foreach (var item in evEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = $"{fieldPath}.evidence",
                    Message = "Each evidence entry must be a JSON object."
                });
                continue;
            }

            string? blockId = item.TryGetProperty("blockId", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() : null;
            string? quote = item.TryGetProperty("quote", out var qEl) && qEl.ValueKind == JsonValueKind.String ? qEl.GetString() : null;
            int? page = item.TryGetProperty("page", out var pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetInt32() : null;
            List<double>? bbox = null;
            if (item.TryGetProperty("bbox", out var boxEl) && boxEl.ValueKind == JsonValueKind.Array)
            {
                bbox = new List<double>();
                foreach (var n in boxEl.EnumerateArray())
                {
                    if (n.ValueKind == JsonValueKind.Number) bbox.Add(n.GetDouble());
                }
            }

            list.Add((blockId, quote, page, bbox));
        }

        return list;
    }

    private DocumentSchemaSpec? ResolveSpec(string expectedSchema, string expectedSchemaVersion)
    {
        var spec = _schemaRegistry?.GetSpec(expectedSchema, expectedSchemaVersion)
            ?? _schemaRegistry?.GetSpec(expectedSchema);
        if (spec != null)
        {
            return spec;
        }

        // Legacy V1 fallback for unit tests that construct DeterministicValidator without ISchemaRegistry
        if (string.Equals(expectedSchema, "SI_V1", StringComparison.OrdinalIgnoreCase))
        {
            return BuiltInDefaultSiV1Spec();
        }

        return null;
    }

    public static DocumentSchemaSpec BuiltInDefaultSiV1Spec() => new()
    {
        TargetSchema = "SI_V1",
        SchemaVersion = "1.0",
        DisplayName = "Shipping Instruction (SI)",
        Maturity = "STABLE",
        Enabled = true,
        ValidatorVersion = "1.0",
        ValidatorPlugin = SiV1Validator.Key,
        Header = new HeaderSpec
        {
            TargetTable = "si_headers",
            PrimaryKey = new PrimaryKeySpec { Column = "id", Strategy = "AUTO_INCREMENT" },
            Fields = new List<FieldSpec>
            {
                new() { Key = "bookingNo", Label = "Booking No.", DataType = "string", Required = true, Column = "booking_no" },
                new() { Key = "shipper", Label = "Shipper", DataType = "string", Required = true, Column = "shipper_name" },
                new() { Key = "consignee", Label = "Consignee", DataType = "string", Required = true, Column = "consignee_name" },
                new() { Key = "notifyParty", Label = "Notify Party", DataType = "string", Required = false, Column = "notify_party" },
                new() { Key = "portOfLoading", Label = "Port of Loading", DataType = "master_data:ports", Required = true, Column = "pol_unlocode", RawColumn = "pol_raw" },
                new() { Key = "portOfDischarge", Label = "Port of Discharge", DataType = "master_data:ports", Required = true, Column = "pod_unlocode", RawColumn = "pod_raw" },
                new() { Key = "totalGrossWeight", Label = "Total Gross Weight", DataType = "weight_kg", Required = false, Column = "total_gross_weight_kg", RawColumn = "total_gross_weight_raw" }
            }
        },
        ChildGroups = new List<ChildGroupSpec>
        {
            new()
            {
                Key = "containers",
                Label = "Containers",
                TargetTable = "si_containers",
                ForeignKeyColumn = "si_header_id",
                ParentKeySource = "HEADER_PK",
                LineNoColumn = "line_no",
                Required = true,
                Fields = new List<FieldSpec>
                {
                    new() { Key = "containerNo", Label = "Container No.", DataType = "string", Required = true, Column = "container_no" },
                    new() { Key = "isoType", Label = "Container Type", DataType = "master_data:container_types", Required = false, Column = "iso_type", RawColumn = "iso_type_raw" },
                    new() { Key = "grossWeight", Label = "Gross Weight", DataType = "weight_kg", Required = false, Column = "gross_weight_kg", RawColumn = "gross_weight_raw" }
                }
            }
        }
    };
}
