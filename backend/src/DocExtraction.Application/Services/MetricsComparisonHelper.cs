using System.Text.Json;
using System.Text.RegularExpressions;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Validation;

namespace DocExtraction.Application.Services;

public class DocumentComparisonResult
{
    public bool IsComparable { get; init; }
    public bool IsExactMatch { get; init; }
    public Dictionary<string, bool> FieldMatches { get; init; } = new(StringComparer.Ordinal);
}

public static class MetricsComparisonHelper
{
    public static readonly string[] SiV1FieldNames =
    {
        "bookingNo",
        "shipper",
        "consignee",
        "notifyParty",
        "portOfLoading",
        "portOfDischarge",
        "totalGrossWeight",
        "containers"
    };

    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// Computes 95% (z = 1.96) Wilson Score Confidence Interval for binomial proportion (Spec 13.2).
    /// </summary>
    public static (double Lower, double Upper) ComputeWilsonConfidenceInterval(int successes, int total, double z = 1.96)
    {
        if (total <= 0)
        {
            return (0.0, 0.0);
        }

        double n = total;
        double p = Math.Clamp(successes / n, 0.0, 1.0);
        double z2 = z * z;
        double denom = 1.0 + z2 / n;
        double center = (p + z2 / (2.0 * n)) / denom;
        double margin = z * Math.Sqrt((p * (1.0 - p) + z2 / (4.0 * n)) / n) / denom;

        return (
            Math.Round(Math.Max(0.0, center - margin), 4),
            Math.Round(Math.Min(1.0, center + margin), 4)
        );
    }

    /// <summary>
    /// Compares DraftJson against FinalJson AFTER canonical field normalization (Spec 13.2).
    /// Spec-driven: supports SI_V1 and any dynamically registered DocumentSchemaSpec.
    /// </summary>
    public static DocumentComparisonResult CompareDraftAndFinal(
        string? draftJson,
        string? finalJson,
        IMasterDataService masterData,
        DocumentSchemaSpec? spec = null)
    {
        if (string.IsNullOrWhiteSpace(draftJson) || string.IsNullOrWhiteSpace(finalJson))
        {
            return new DocumentComparisonResult { IsComparable = false, IsExactMatch = false };
        }

        try
        {
            using var draftDoc = JsonDocument.Parse(draftJson);
            using var finalDoc = JsonDocument.Parse(finalJson);

            var draftRoot = draftDoc.RootElement;
            var finalRoot = finalDoc.RootElement;
            if (draftRoot.ValueKind != JsonValueKind.Object || finalRoot.ValueKind != JsonValueKind.Object)
            {
                return new DocumentComparisonResult { IsComparable = false, IsExactMatch = false };
            }

            if (!finalRoot.TryGetProperty("data", out var finalData) || finalData.ValueKind != JsonValueKind.Object)
            {
                return new DocumentComparisonResult { IsComparable = false, IsExactMatch = false };
            }

            var effectiveSpec = spec ?? InferSpecOrFallback(draftRoot);
            var matches = new Dictionary<string, bool>(StringComparer.Ordinal);

            foreach (var fieldSpec in effectiveSpec.Header.Fields)
            {
                var draftRaw = ReadDraftScalarRaw(draftRoot, fieldSpec.Key);
                matches[fieldSpec.Key] = CompareScalarField(fieldSpec, draftRaw, finalData, masterData);
            }

            foreach (var groupSpec in effectiveSpec.ChildGroups)
            {
                matches[groupSpec.Key] = CompareChildGroup(groupSpec, draftRoot, finalData, masterData);
            }

            return new DocumentComparisonResult
            {
                IsComparable = matches.Count > 0,
                IsExactMatch = matches.Count > 0 && matches.Values.All(v => v),
                FieldMatches = matches
            };
        }
        catch (JsonException)
        {
            return new DocumentComparisonResult { IsComparable = false, IsExactMatch = false };
        }
    }

    private static DocumentSchemaSpec InferSpecOrFallback(JsonElement draftRoot)
    {
        var schema = draftRoot.TryGetProperty("schema", out var schEl) && schEl.ValueKind == JsonValueKind.String
            ? schEl.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(schema) || string.Equals(schema, "SI_V1", StringComparison.OrdinalIgnoreCase))
        {
            return DeterministicValidator.BuiltInDefaultSiV1Spec();
        }

        // Synthesize minimal dynamic spec from draft JSON structure
        var spec = new DocumentSchemaSpec { TargetSchema = schema };
        foreach (var prop in draftRoot.EnumerateObject())
        {
            if (prop.Name is "schema" or "schemaVersion") continue;
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;

            if (prop.Value.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                var group = new ChildGroupSpec { Key = prop.Name, Label = prop.Name };
                var firstItem = itemsEl.EnumerateArray().FirstOrDefault(e => e.ValueKind == JsonValueKind.Object);
                if (firstItem.ValueKind == JsonValueKind.Object)
                {
                    foreach (var sub in firstItem.EnumerateObject())
                    {
                        group.Fields.Add(new FieldSpec { Key = sub.Name, Label = sub.Name, DataType = "string" });
                    }
                }
                spec.ChildGroups.Add(group);
            }
            else
            {
                spec.Header.Fields.Add(new FieldSpec { Key = prop.Name, Label = prop.Name, DataType = "string" });
            }
        }
        return spec;
    }

    private static bool CompareScalarField(
        FieldSpec fieldSpec,
        string? draftRaw,
        JsonElement finalContainer,
        IMasterDataService masterData)
    {
        var dataType = (fieldSpec.DataType ?? "string").Trim().ToLowerInvariant();

        if (dataType == "master_data:ports")
        {
            return ComparePort(draftRaw, finalContainer, fieldSpec.Key, masterData);
        }

        if (dataType == "weight_kg")
        {
            return CompareNumericWithUnit(draftRaw, finalContainer, $"{fieldSpec.Key}Kg", $"{fieldSpec.Key}Raw",
                raw =>
                {
                    var r = WeightParser.Parse(raw);
                    return (r.Success, r.WeightKg);
                });
        }

        if (dataType == "dimension_cm")
        {
            return CompareNumericWithUnit(draftRaw, finalContainer, $"{fieldSpec.Key}Cm", $"{fieldSpec.Key}Raw",
                raw =>
                {
                    var r = BuiltInValueParsers.ParseDimensionCm(raw);
                    return (r.Success, r.Value);
                });
        }

        if (dataType == "temperature_c")
        {
            return CompareNumericWithUnit(draftRaw, finalContainer, $"{fieldSpec.Key}C", $"{fieldSpec.Key}Raw",
                raw =>
                {
                    var r = BuiltInValueParsers.ParseTemperatureC(raw);
                    return (r.Success, r.Value);
                });
        }

        if (dataType == "number")
        {
            double? finalNum = finalContainer.TryGetProperty(fieldSpec.Key, out var nEl) && nEl.ValueKind == JsonValueKind.Number
                ? nEl.GetDouble()
                : null;
            var normDraft = NormalizeText(draftRaw);
            if (normDraft == null && !finalNum.HasValue) return true;
            if (normDraft == null || !finalNum.HasValue) return false;
            var parsed = BuiltInValueParsers.ParseNumber(normDraft);
            return parsed.Success && parsed.Value.HasValue && Math.Abs(parsed.Value.Value - finalNum.Value) <= 0.01;
        }

        if (dataType == "date")
        {
            var finalDate = ReadFinalString(finalContainer, fieldSpec.Key);
            var normDraft = NormalizeText(draftRaw);
            if (normDraft == null && NormalizeText(finalDate) == null) return true;
            if (normDraft == null || finalDate == null) return false;
            var parsed = BuiltInValueParsers.ParseDate(normDraft);
            return parsed.Success && string.Equals(parsed.IsoDate, finalDate.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        if (dataType.StartsWith("master_data:", StringComparison.Ordinal))
        {
            var dictName = dataType["master_data:".Length..];
            var finalCode = ReadFinalString(finalContainer, fieldSpec.Key);
            var finalRaw = ReadFinalString(finalContainer, $"{fieldSpec.Key}Raw");
            var normDraft = NormalizeText(draftRaw);
            if (normDraft == null && NormalizeText(finalCode) == null && NormalizeText(finalRaw) == null) return true;
            if (normDraft == null) return false;

            if (!string.IsNullOrWhiteSpace(finalCode))
            {
                var lookup = masterData.Lookup(dictName, normDraft);
                if (lookup.Found && !lookup.IsAmbiguous && !string.IsNullOrWhiteSpace(lookup.NormalizedCode))
                {
                    return string.Equals(lookup.NormalizedCode, finalCode, StringComparison.OrdinalIgnoreCase);
                }
            }
            return CompareNormalizedString(normDraft, finalRaw ?? finalCode, caseInsensitive: true);
        }

        // Special container number normalization if key is containerNo
        if (string.Equals(fieldSpec.Key, "containerNo", StringComparison.OrdinalIgnoreCase))
        {
            var dNo = NormalizeContainerNo(draftRaw);
            var fNo = NormalizeContainerNo(ReadFinalString(finalContainer, fieldSpec.Key));
            return string.Equals(dNo, fNo, StringComparison.OrdinalIgnoreCase);
        }

        return CompareNormalizedString(draftRaw, ReadFinalString(finalContainer, fieldSpec.Key), caseInsensitive: true);
    }

    private static bool CompareChildGroup(
        ChildGroupSpec groupSpec,
        JsonElement draftRoot,
        JsonElement finalData,
        IMasterDataService masterData)
    {
        var draftRows = new List<string>();
        if (draftRoot.TryGetProperty(groupSpec.Key, out var gWrap) &&
            gWrap.ValueKind == JsonValueKind.Object &&
            gWrap.TryGetProperty("items", out var itemsEl) &&
            itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                draftRows.Add(BuildCanonicalDraftRowKey(groupSpec, item, masterData));
            }
        }

        var finalRows = new List<string>();
        if (finalData.TryGetProperty(groupSpec.Key, out var finalArr) && finalArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in finalArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                finalRows.Add(BuildCanonicalFinalRowKey(groupSpec, item));
            }
        }

        if (draftRows.Count != finalRows.Count)
        {
            return false;
        }

        draftRows.Sort(StringComparer.OrdinalIgnoreCase);
        finalRows.Sort(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < draftRows.Count; i++)
        {
            if (!string.Equals(draftRows[i], finalRows[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildCanonicalDraftRowKey(ChildGroupSpec groupSpec, JsonElement item, IMasterDataService masterData)
    {
        var parts = new List<string>(groupSpec.Fields.Count);
        foreach (var f in groupSpec.Fields)
        {
            var raw = NormalizeText(ReadDraftScalarRaw(item, f.Key));
            var dt = (f.DataType ?? "string").Trim().ToLowerInvariant();
            string canonical;
            if (raw == null)
            {
                canonical = "";
            }
            else if (string.Equals(f.Key, "containerNo", StringComparison.OrdinalIgnoreCase))
            {
                canonical = NormalizeContainerNo(raw) ?? "";
            }
            else if (dt == "weight_kg")
            {
                var p = WeightParser.Parse(raw);
                canonical = p.Success && p.WeightKg.HasValue ? p.WeightKg.Value.ToString("F2") : raw.ToUpperInvariant();
            }
            else if (dt == "dimension_cm")
            {
                var p = BuiltInValueParsers.ParseDimensionCm(raw);
                canonical = p.Success && p.Value.HasValue ? p.Value.Value.ToString("F2") : raw.ToUpperInvariant();
            }
            else if (dt == "temperature_c")
            {
                var p = BuiltInValueParsers.ParseTemperatureC(raw);
                canonical = p.Success && p.Value.HasValue ? p.Value.Value.ToString("F2") : raw.ToUpperInvariant();
            }
            else if (dt == "number")
            {
                var p = BuiltInValueParsers.ParseNumber(raw);
                canonical = p.Success && p.Value.HasValue ? p.Value.Value.ToString("F2") : raw.ToUpperInvariant();
            }
            else if (dt == "date")
            {
                var p = BuiltInValueParsers.ParseDate(raw);
                canonical = p.Success && p.IsoDate != null ? p.IsoDate : raw.ToUpperInvariant();
            }
            else if (dt.StartsWith("master_data:", StringComparison.Ordinal))
            {
                var dict = dt["master_data:".Length..];
                var lookup = masterData.Lookup(dict, raw);
                canonical = lookup.Found && !lookup.IsAmbiguous && !string.IsNullOrWhiteSpace(lookup.NormalizedCode)
                    ? lookup.NormalizedCode.ToUpperInvariant()
                    : raw.ToUpperInvariant();
            }
            else
            {
                canonical = raw.ToUpperInvariant();
            }

            parts.Add($"{f.Key}={canonical}");
        }
        return string.Join("|", parts);
    }

    private static string BuildCanonicalFinalRowKey(ChildGroupSpec groupSpec, JsonElement item)
    {
        var parts = new List<string>(groupSpec.Fields.Count);
        foreach (var f in groupSpec.Fields)
        {
            var dt = (f.DataType ?? "string").Trim().ToLowerInvariant();
            string canonical;
            if (string.Equals(f.Key, "containerNo", StringComparison.OrdinalIgnoreCase))
            {
                canonical = NormalizeContainerNo(ReadFinalString(item, f.Key)) ?? "";
            }
            else if (dt == "weight_kg")
            {
                canonical = ReadFinalNumericOrRaw(item, $"{f.Key}Kg", $"{f.Key}Raw");
            }
            else if (dt == "dimension_cm")
            {
                canonical = ReadFinalNumericOrRaw(item, $"{f.Key}Cm", $"{f.Key}Raw");
            }
            else if (dt == "temperature_c")
            {
                canonical = ReadFinalNumericOrRaw(item, $"{f.Key}C", $"{f.Key}Raw");
            }
            else if (dt == "number")
            {
                canonical = item.TryGetProperty(f.Key, out var nEl) && nEl.ValueKind == JsonValueKind.Number
                    ? nEl.GetDouble().ToString("F2")
                    : (NormalizeText(ReadFinalString(item, f.Key))?.ToUpperInvariant() ?? "");
            }
            else if (dt.StartsWith("master_data:", StringComparison.Ordinal))
            {
                canonical = NormalizeText(ReadFinalString(item, f.Key))?.ToUpperInvariant()
                            ?? NormalizeText(ReadFinalString(item, $"{f.Key}Raw"))?.ToUpperInvariant()
                            ?? "";
            }
            else
            {
                canonical = NormalizeText(ReadFinalString(item, f.Key))?.ToUpperInvariant() ?? "";
            }

            parts.Add($"{f.Key}={canonical}");
        }
        return string.Join("|", parts);
    }

    private static string ReadFinalNumericOrRaw(JsonElement item, string numProp, string rawProp)
    {
        if (item.TryGetProperty(numProp, out var nEl) && nEl.ValueKind == JsonValueKind.Number)
        {
            return nEl.GetDouble().ToString("F2");
        }
        return NormalizeText(ReadFinalString(item, rawProp))?.ToUpperInvariant() ?? "";
    }

    private static bool CompareNumericWithUnit(
        string? draftRaw,
        JsonElement finalContainer,
        string numProp,
        string rawProp,
        Func<string, (bool Success, double? Value)> parser)
    {
        double? finalVal = finalContainer.TryGetProperty(numProp, out var numEl) && numEl.ValueKind == JsonValueKind.Number
            ? numEl.GetDouble()
            : null;
        string? finalRaw = ReadFinalString(finalContainer, rawProp);

        var normDraft = NormalizeText(draftRaw);
        if (normDraft == null && !finalVal.HasValue && NormalizeText(finalRaw) == null)
        {
            return true;
        }
        if (normDraft == null)
        {
            return false;
        }

        if (finalVal.HasValue)
        {
            var parsed = parser(normDraft);
            if (parsed.Success && parsed.Value.HasValue)
            {
                return Math.Abs(parsed.Value.Value - finalVal.Value) <= 0.01;
            }
            return false;
        }

        return CompareNormalizedString(normDraft, finalRaw, caseInsensitive: true);
    }

    private static string? ReadDraftScalarRaw(JsonElement draftRoot, string fieldName)
    {
        if (!draftRoot.TryGetProperty(fieldName, out var fieldEl) || fieldEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (fieldEl.TryGetProperty("status", out var statusEl) &&
            statusEl.ValueKind == JsonValueKind.String &&
            !string.Equals(statusEl.GetString(), "PRESENT", StringComparison.Ordinal))
        {
            return null;
        }

        return fieldEl.TryGetProperty("rawValue", out var rawEl) && rawEl.ValueKind == JsonValueKind.String
            ? rawEl.GetString()
            : null;
    }

    private static string? ReadFinalString(JsonElement finalData, string propName)
    {
        if (!finalData.TryGetProperty(propName, out var el))
        {
            return null;
        }

        return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    }

    private static bool CompareNormalizedString(string? a, string? b, bool caseInsensitive)
    {
        var na = NormalizeText(a);
        var nb = NormalizeText(b);
        if (na == null && nb == null) return true;
        if (na == null || nb == null) return false;
        return string.Equals(na, nb, caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool ComparePort(
        string? draftRaw,
        JsonElement finalData,
        string propName,
        IMasterDataService masterData)
    {
        string? finalRaw = null;
        string? finalCode = null;
        if (finalData.TryGetProperty(propName, out var portEl) && portEl.ValueKind == JsonValueKind.Object)
        {
            if (portEl.TryGetProperty("rawValue", out var rEl) && rEl.ValueKind == JsonValueKind.String)
                finalRaw = rEl.GetString();
            if (portEl.TryGetProperty("unlocode", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                finalCode = cEl.GetString();
        }

        var normDraft = NormalizeText(draftRaw);
        var normFinalRaw = NormalizeText(finalRaw);
        if (normDraft == null && normFinalRaw == null && string.IsNullOrWhiteSpace(finalCode))
        {
            return true;
        }
        if (normDraft == null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(finalCode))
        {
            var lookup = masterData.LookupPort(normDraft);
            if (lookup.Found && !lookup.IsAmbiguous && !string.IsNullOrWhiteSpace(lookup.NormalizedCode))
            {
                return string.Equals(lookup.NormalizedCode, finalCode, StringComparison.OrdinalIgnoreCase);
            }
        }

        return CompareNormalizedString(normDraft, normFinalRaw, caseInsensitive: true);
    }

    private static string? NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return MultiSpaceRegex.Replace(value.Trim(), " ");
    }

    private static string? NormalizeContainerNo(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Regex.Replace(value.Trim().ToUpperInvariant(), @"[\s\-]", "");
    }
}
