using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Validation;

namespace DocExtraction.Application.Services;

/// <summary>
/// Hydrates a Sparse JSON extraction output (where finetuned models emit only PRESENT fields,
/// optionally using compact `blockId` / `blockIds` references instead of repeating verbatim `quote` text)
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

    private static Dictionary<string, string>? BuildBlockTextLookup(DocumentRepresentationDto? representation)
    {
        if (representation == null)
        {
            return null;
        }

        var index = EvidenceIntegrityValidator.BuildBlockIndex(representation);
        var lookup = new Dictionary<string, string>(index.Count, StringComparer.Ordinal);
        foreach (var kv in index)
        {
            lookup[kv.Key] = kv.Value.Block.Text ?? string.Empty;
        }
        return lookup;
    }

    private static List<object> BuildEvidenceFromBlockIds(
        IEnumerable<string> blockIds,
        IReadOnlyDictionary<string, string>? blockTextById)
    {
        var items = new List<object>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawId in blockIds)
        {
            var bid = rawId?.Trim();
            if (string.IsNullOrWhiteSpace(bid) || !seen.Add(bid))
            {
                continue;
            }

            var quote = (blockTextById != null && blockTextById.TryGetValue(bid, out var txt))
                ? txt
                : string.Empty;

            items.Add(new Dictionary<string, object?>
            {
                ["blockId"] = bid,
                ["quote"] = quote
            });
        }
        return items;
    }

    private static object HydrateScalarElement(
        JsonElement el,
        IReadOnlyDictionary<string, string>? blockTextById)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return el.Clone();
        }

        // If status is already explicitly present, preserve the object (ensuring evidence array exists)
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        var compactBlockIds = new List<string>();
        foreach (var prop in el.EnumerateObject())
        {
            if (string.Equals(prop.Name, "blockId", StringComparison.Ordinal))
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var s = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) compactBlockIds.Add(s);
                }
                continue;
            }

            if (string.Equals(prop.Name, "blockIds", StringComparison.Ordinal))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var s = item.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) compactBlockIds.Add(s);
                        }
                    }
                }
                continue;
            }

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
            dict["evidence"] = compactBlockIds.Count > 0
                ? BuildEvidenceFromBlockIds(compactBlockIds, blockTextById)
                : Array.Empty<object>();
        }
        else if (dict["evidence"] is JsonElement evArr && evArr.ValueKind == JsonValueKind.Array && blockTextById != null)
        {
            // Backfill missing quote on any evidence entry that supplied only blockId
            var hydratedEv = new List<object>();
            var needsRewrite = false;
            foreach (var evItem in evArr.EnumerateArray())
            {
                if (evItem.ValueKind == JsonValueKind.Object &&
                    evItem.TryGetProperty("blockId", out var bidEl) &&
                    bidEl.ValueKind == JsonValueKind.String &&
                    (!evItem.TryGetProperty("quote", out var qEl) || qEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(qEl.GetString())))
                {
                    var bid = bidEl.GetString() ?? string.Empty;
                    var quote = blockTextById.TryGetValue(bid, out var txt) ? txt : string.Empty;
                    var evDict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var p in evItem.EnumerateObject())
                    {
                        evDict[p.Name] = p.Value.Clone();
                    }
                    evDict["quote"] = quote;
                    hydratedEv.Add(evDict);
                    needsRewrite = true;
                }
                else
                {
                    hydratedEv.Add(evItem.Clone());
                }
            }
            if (needsRewrite)
            {
                dict["evidence"] = hydratedEv;
            }
        }

        return dict;
    }

    public static string HydrateToFullSchema(
        string sparseJson,
        DocumentSchemaSpec spec,
        string expectedSchema,
        string expectedSchemaVersion,
        DocumentRepresentationDto? representation = null)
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

            var blockTextById = BuildBlockTextLookup(representation);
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
                    output[field.Key] = HydrateScalarElement(existingEl, blockTextById);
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
                                    rowDict[subField.Key] = HydrateScalarElement(subEl, blockTextById);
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
