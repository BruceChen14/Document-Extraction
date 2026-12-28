using System.Text.Json;
using DocExtraction.Application.SchemaSpec;

namespace DocExtraction.Application.Services;

/// <summary>
/// Hydrates a Sparse JSON extraction output (where finetuned models emit only PRESENT fields)
/// back into the full canonical schema JSON expected by DeterministicValidator, Review UI, and Outbox.
/// Preserves any unexpected/unknown keys untouched so DeterministicValidator still blocks hallucinations.
/// </summary>
public static class SparseExtractionHydrator
{
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true
    };

    private static object CreateNotFoundField() => new
    {
        rawValue = (string?)null,
        status = "NOT_FOUND",
        evidence = Array.Empty<object>()
    };

    private static object CreateNotFoundGroup() => new
    {
        status = "NOT_FOUND",
        items = Array.Empty<object>(),
        evidence = Array.Empty<object>()
    };

    private static object HydrateScalarElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return el.Clone();
        }

        // If status is already explicitly present, preserve the object (ensuring evidence array exists)
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in el.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.Clone();
        }

        if (!dict.ContainsKey("status"))
        {
            var hasRaw = el.TryGetProperty("rawValue", out var rv) &&
                         rv.ValueKind == JsonValueKind.String &&
                         !string.IsNullOrWhiteSpace(rv.GetString());
            dict["status"] = hasRaw ? "PRESENT" : "NOT_FOUND";
        }

        if (!dict.ContainsKey("rawValue"))
        {
            dict["rawValue"] = null;
        }

        if (!dict.ContainsKey("evidence"))
        {
            dict["evidence"] = Array.Empty<object>();
        }

        return dict;
    }

    public static string HydrateToFullSchema(
        string sparseJson,
        DocumentSchemaSpec spec,
        string expectedSchema,
        string expectedSchemaVersion)
    {
        if (string.IsNullOrWhiteSpace(sparseJson))
        {
            return sparseJson;
        }

        try
        {
            using var doc = JsonDocument.Parse(sparseJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return sparseJson;
            }

            var output = new Dictionary<string, object?>(StringComparer.Ordinal);
            var knownRootKeys = new HashSet<string>(StringComparer.Ordinal) { "schema", "schemaVersion" };

            output["schema"] = root.TryGetProperty("schema", out var schEl) && schEl.ValueKind == JsonValueKind.String
                ? schEl.GetString()
                : expectedSchema;
            output["schemaVersion"] = root.TryGetProperty("schemaVersion", out var verEl) && verEl.ValueKind == JsonValueKind.String
                ? verEl.GetString()
                : expectedSchemaVersion;

            foreach (var field in spec.Header.Fields)
            {
                knownRootKeys.Add(field.Key);
                if (root.TryGetProperty(field.Key, out var existingEl))
                {
                    output[field.Key] = HydrateScalarElement(existingEl);
                }
                else
                {
                    output[field.Key] = CreateNotFoundField();
                }
            }

            foreach (var group in spec.ChildGroups)
            {
                knownRootKeys.Add(group.Key);
                if (root.TryGetProperty(group.Key, out var groupEl) && groupEl.ValueKind == JsonValueKind.Object)
                {
                    if (groupEl.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                    {
                        var hydratedRows = new List<object?>();
                        foreach (var itemEl in itemsEl.EnumerateArray())
                        {
                            if (itemEl.ValueKind != JsonValueKind.Object)
                            {
                                hydratedRows.Add(itemEl.Clone());
                                continue;
                            }

                            var rowDict = new Dictionary<string, object?>(StringComparer.Ordinal);
                            var knownRowKeys = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var subField in group.Fields)
                            {
                                knownRowKeys.Add(subField.Key);
                                if (itemEl.TryGetProperty(subField.Key, out var subEl))
                                {
                                    rowDict[subField.Key] = HydrateScalarElement(subEl);
                                }
                                else
                                {
                                    rowDict[subField.Key] = CreateNotFoundField();
                                }
                            }

                            // Preserve unknown item keys so DeterministicValidator still flags them as BLOCKING_ERROR
                            foreach (var extra in itemEl.EnumerateObject())
                            {
                                if (!knownRowKeys.Contains(extra.Name))
                                {
                                    rowDict[extra.Name] = extra.Value.Clone();
                                }
                            }

                            hydratedRows.Add(rowDict);
                        }

                        var groupDict = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["status"] = groupEl.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String
                                ? stEl.GetString()
                                : (hydratedRows.Count > 0 ? "PRESENT" : "NOT_FOUND"),
                            ["items"] = hydratedRows,
                            ["evidence"] = groupEl.TryGetProperty("evidence", out var evEl)
                                ? evEl.Clone()
                                : Array.Empty<object>()
                        };

                        foreach (var extraG in groupEl.EnumerateObject())
                        {
                            if (!groupDict.ContainsKey(extraG.Name))
                            {
                                groupDict[extraG.Name] = extraG.Value.Clone();
                            }
                        }

                        output[group.Key] = groupDict;
                    }
                    else
                    {
                        // Malformed group (missing items array): keep as-is so validator flags it
                        output[group.Key] = groupEl.Clone();
                    }
                }
                else
                {
                    output[group.Key] = CreateNotFoundGroup();
                }
            }

            // Preserve any unknown root keys so DeterministicValidator still flags them as BLOCKING_ERROR
            foreach (var prop in root.EnumerateObject())
            {
                if (!knownRootKeys.Contains(prop.Name))
                {
                    output[prop.Name] = prop.Value.Clone();
                }
            }

            return JsonSerializer.Serialize(output, PrettyOptions);
        }
        catch (JsonException)
        {
            return sparseJson;
        }
    }
}
