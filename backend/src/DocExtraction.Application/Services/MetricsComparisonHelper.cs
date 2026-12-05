using System.Text.Json;
using System.Text.RegularExpressions;
using DocExtraction.Application.Interfaces;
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
    /// Ignores JSON formatting, key order, and minor whitespace differences.
    /// </summary>
    public static DocumentComparisonResult CompareDraftAndFinal(
        string? draftJson,
        string? finalJson,
        IMasterDataService masterData)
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

            var matches = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["bookingNo"] = CompareNormalizedString(
                    ReadDraftScalarRaw(draftRoot, "bookingNo"),
                    ReadFinalString(finalData, "bookingNo"),
                    caseInsensitive: true),
                ["shipper"] = CompareNormalizedString(
                    ReadDraftScalarRaw(draftRoot, "shipper"),
                    ReadFinalString(finalData, "shipper"),
                    caseInsensitive: true),
                ["consignee"] = CompareNormalizedString(
                    ReadDraftScalarRaw(draftRoot, "consignee"),
                    ReadFinalString(finalData, "consignee"),
                    caseInsensitive: true),
                ["notifyParty"] = CompareNormalizedString(
                    ReadDraftScalarRaw(draftRoot, "notifyParty"),
                    ReadFinalString(finalData, "notifyParty"),
                    caseInsensitive: true),
                ["portOfLoading"] = ComparePort(
                    ReadDraftScalarRaw(draftRoot, "portOfLoading"),
                    finalData,
                    "portOfLoading",
                    masterData),
                ["portOfDischarge"] = ComparePort(
                    ReadDraftScalarRaw(draftRoot, "portOfDischarge"),
                    finalData,
                    "portOfDischarge",
                    masterData),
                ["totalGrossWeight"] = CompareTotalWeight(
                    ReadDraftScalarRaw(draftRoot, "totalGrossWeight"),
                    finalData),
                ["containers"] = CompareContainers(draftRoot, finalData, masterData)
            };

            return new DocumentComparisonResult
            {
                IsComparable = true,
                IsExactMatch = matches.Values.All(v => v),
                FieldMatches = matches
            };
        }
        catch (JsonException)
        {
            return new DocumentComparisonResult { IsComparable = false, IsExactMatch = false };
        }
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

        // Prefer comparing normalized UN/LOCODE when both resolve cleanly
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

    private static bool CompareTotalWeight(string? draftRaw, JsonElement finalData)
    {
        double? finalKg = null;
        string? finalRaw = null;
        if (finalData.TryGetProperty("totalGrossWeightKg", out var kgEl) && kgEl.ValueKind == JsonValueKind.Number)
        {
            finalKg = kgEl.GetDouble();
        }
        if (finalData.TryGetProperty("totalGrossWeightRaw", out var rawEl) && rawEl.ValueKind == JsonValueKind.String)
        {
            finalRaw = rawEl.GetString();
        }

        var normDraft = NormalizeText(draftRaw);
        if (normDraft == null && !finalKg.HasValue && NormalizeText(finalRaw) == null)
        {
            return true;
        }
        if (normDraft == null)
        {
            return false;
        }

        if (finalKg.HasValue)
        {
            var parsed = WeightParser.Parse(normDraft);
            if (parsed.Success && parsed.WeightKg.HasValue)
            {
                return Math.Abs(parsed.WeightKg.Value - finalKg.Value) <= 0.01;
            }
            return false;
        }

        return CompareNormalizedString(normDraft, finalRaw, caseInsensitive: true);
    }

    private static bool CompareContainers(JsonElement draftRoot, JsonElement finalData, IMasterDataService masterData)
    {
        var draftContainers = new List<(string? No, string? Iso, double? WeightKg, string? WeightRaw)>();
        if (draftRoot.TryGetProperty("containers", out var cWrap) &&
            cWrap.ValueKind == JsonValueKind.Object &&
            cWrap.TryGetProperty("items", out var itemsEl) &&
            itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var no = NormalizeContainerNo(ReadDraftScalarRaw(item, "containerNo"));
                var isoRaw = NormalizeText(ReadDraftScalarRaw(item, "isoType"));
                string? isoCode = null;
                if (isoRaw != null)
                {
                    var lookup = masterData.LookupContainerType(isoRaw);
                    isoCode = lookup.Found && !lookup.IsAmbiguous ? lookup.NormalizedCode : isoRaw.ToUpperInvariant();
                }

                var wRaw = NormalizeText(ReadDraftScalarRaw(item, "grossWeight"));
                double? wKg = null;
                if (wRaw != null)
                {
                    var parsed = WeightParser.Parse(wRaw);
                    if (parsed.Success) wKg = parsed.WeightKg;
                }

                draftContainers.Add((no, isoCode, wKg, wRaw));
            }
        }

        var finalContainers = new List<(string? No, string? Iso, double? WeightKg, string? WeightRaw)>();
        if (finalData.TryGetProperty("containers", out var finalArr) && finalArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in finalArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var no = NormalizeContainerNo(ReadFinalString(item, "containerNo"));
                var iso = NormalizeText(ReadFinalString(item, "isoType"))?.ToUpperInvariant()
                          ?? NormalizeText(ReadFinalString(item, "isoTypeRaw"))?.ToUpperInvariant();
                double? wKg = item.TryGetProperty("grossWeightKg", out var kgEl) && kgEl.ValueKind == JsonValueKind.Number
                    ? kgEl.GetDouble()
                    : null;
                var wRaw = NormalizeText(ReadFinalString(item, "grossWeightRaw"));
                finalContainers.Add((no, iso, wKg, wRaw));
            }
        }

        if (draftContainers.Count != finalContainers.Count)
        {
            return false;
        }

        // Order-insensitive canonical comparison by containerNo, iso, weight
        var sortedDraft = draftContainers
            .OrderBy(c => c.No ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Iso ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.WeightKg ?? -1)
            .ToList();
        var sortedFinal = finalContainers
            .OrderBy(c => c.No ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Iso ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.WeightKg ?? -1)
            .ToList();

        for (int i = 0; i < sortedDraft.Count; i++)
        {
            var d = sortedDraft[i];
            var f = sortedFinal[i];
            if (!string.Equals(d.No, f.No, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(d.Iso, f.Iso, StringComparison.OrdinalIgnoreCase)) return false;

            if (d.WeightKg.HasValue && f.WeightKg.HasValue)
            {
                if (Math.Abs(d.WeightKg.Value - f.WeightKg.Value) > 0.01) return false;
            }
            else if (d.WeightKg.HasValue != f.WeightKg.HasValue)
            {
                return false;
            }
            else if (!CompareNormalizedString(d.WeightRaw, f.WeightRaw, caseInsensitive: true))
            {
                return false;
            }
        }

        return true;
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
