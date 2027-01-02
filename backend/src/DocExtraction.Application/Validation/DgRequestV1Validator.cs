using System.Text.Json;
using System.Text.RegularExpressions;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Validation;

/// <summary>
/// DG_REQUEST_V1 domain-specific deterministic validation plugin:
/// 1. Prevents False Auto-Approval when the LLM drops goods items in multi-item emails
///    (compares extracted goods count vs explicit UN / Proper Shipping Name markers in LATEST_BODY).
/// 2. Detects cross-line flashpoint leaks (e.g. grabbing '3'/'31'/'25' from line 24 Packing Code or line 25 Marine Pollutant
///    when line 23 Flashpoint is blank).
/// 3. Prevents under-extracting multi-type container requests (e.g. '20GP*1 40GP*2' extracted as only 1 container row).
/// </summary>
public sealed class DgRequestV1Validator : IDocumentTypeValidator
{
    public const string Key = "dg_request_v1";
    public string PluginKey => Key;

    private static readonly Regex UnMarkerRegex = new(
        @"(?im)^(?:\s*\d{1,2}\s*[:.)]\s*)?UN\s*(?:No\.?|Number|#)?\s*[:：]\s*(?:\r?\n\s*)?(?:UN\s*)?\d{4}\b",
        RegexOptions.Compiled);

    private static readonly Regex PsnMarkerRegex = new(
        @"(?im)^(?:\s*\d{1,2}\s*[:.)]\s*)?Proper\s+Shipping\s+Name(?:\s*\([^)]*\))?\s*[:：]\s*\S+",
        RegexOptions.Compiled);

    private static readonly Regex ContainerSpecRegex = new(
        @"(?i)\b(20|40)\s*(GP|DC|HQ|HC|RF|RH|RQ|TK|OT|FR)\s*(?:[*xX×_]\s*(\d+)|\s+(\d+)\b)",
        RegexOptions.Compiled);

    private static readonly Regex QtyFirstContainerSpecRegex = new(
        @"(?i)\b(\d+)\s*[*xX×]\s*(20|40)\s*(GP|DC|HQ|HC|RF|RH|RQ|TK|OT|FR)\b",
        RegexOptions.Compiled);

    private static readonly Regex CrossLineFlashpointQuoteRegex = new(
        @"(?i)(?:^\s*2[45]\s*:|packing\s*group|packing\s*code|marine\s*pollutant)",
        RegexOptions.Compiled);

    private static readonly Regex FlashpointKeywordRegex = new(
        @"(?i)(?:flash\s*point|flashpoint|f\.?\s*p\.?\s*[:：]|閃點|闪点)",
        RegexOptions.Compiled);

    private static readonly Regex PackagingCodeLeakRegex = new(
        @"(?i)\b\d{1,2}[A-Z]{1,2}\d?\b",
        RegexOptions.Compiled);

    public void Validate(DocumentTypeValidationContext context)
    {
        var bodyText = ExtractLatestBodyText(context);
        var subjectText = context.Representation?.Email?.Headers?.Subject ?? string.Empty;

        var extractedGoods = context.NormalizedChildGroups.TryGetValue("goods", out var gList)
            ? gList
            : new List<Dictionary<string, object?>>();

        var extractedContainers = context.NormalizedChildGroups.TryGetValue("containers", out var cList)
            ? cList
            : new List<Dictionary<string, object?>>();

        // 1. Goods completeness guard (eliminates False Auto-Approval on multi-item truncation)
        if (!string.IsNullOrWhiteSpace(bodyText))
        {
            var unMatches = UnMarkerRegex.Matches(bodyText).Count;
            var psnMatches = PsnMarkerRegex.Matches(bodyText).Count;
            var expectedMinGoods = Math.Max(unMatches, psnMatches);

            if (expectedMinGoods > 0 && extractedGoods.Count < expectedMinGoods)
            {
                context.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "INCOMPLETE_GOODS_EXTRACTION",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "goods",
                    RawValue = extractedGoods.Count.ToString(),
                    Message = $"Email latest body contains {expectedMinGoods} explicit DG item marker(s) (UN={unMatches}, PSN={psnMatches}), but only {extractedGoods.Count} goods item(s) were extracted."
                });
            }
        }

        // 2. Multi-type container completeness guard
        var distinctCtnrTypes = DetectDistinctContainerTypes(subjectText, bodyText);
        if (distinctCtnrTypes.Count > 1 && extractedContainers.Count < distinctCtnrTypes.Count)
        {
            context.Issues.Add(new ValidationIssue
            {
                ErrorCode = "INCOMPLETE_CONTAINER_EXTRACTION",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "containers",
                RawValue = extractedContainers.Count.ToString(),
                Message = $"Email specifies {distinctCtnrTypes.Count} distinct container size/type entries ({string.Join(", ", distinctCtnrTypes)}), but only {extractedContainers.Count} container row(s) were extracted."
            });
        }

        // 3. Cross-line flashPoint leak check (e.g. blank '23: Flashpoint' grabbing '3'/'31' from '24: Packing Code' or '25' from '25: Marine Pollutant')
        ValidateFlashPointEvidence(context);
    }

    private static string ExtractLatestBodyText(DocumentTypeValidationContext context)
    {
        var email = context.Representation?.Email;
        if (email == null) return string.Empty;

        if (email.Blocks != null && email.Blocks.Count > 0)
        {
            var latestLines = email.Blocks
                .Where(b => string.Equals(b.Section, "LATEST_BODY", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(b.Text))
                .Select(b => b.Text.Trim())
                .ToList();
            if (latestLines.Count > 0)
            {
                return string.Join("\n", latestLines);
            }
        }

        return email.LatestBodyText ?? string.Empty;
    }

    private static HashSet<string> DetectDistinctContainerTypes(string subject, string body)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Scan(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match m in ContainerSpecRegex.Matches(text))
            {
                found.Add($"{m.Groups[1].Value}{NormalizeContainerType(m.Groups[2].Value)}");
            }
            foreach (Match m in QtyFirstContainerSpecRegex.Matches(text))
            {
                found.Add($"{m.Groups[2].Value}{NormalizeContainerType(m.Groups[3].Value)}");
            }
        }

        // Prefer subject first; only scan body if subject had no container specs
        Scan(subject);
        if (found.Count == 0 && !string.IsNullOrWhiteSpace(body))
        {
            // Scan only lines mentioning Container / Total / Ctnr to avoid false hits in remarks
            var ctnrLines = body.Split('\n')
                .Where(l => l.Contains("container", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("ctnr", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("totally", StringComparison.OrdinalIgnoreCase));
            Scan(string.Join("\n", ctnrLines));
        }

        return found;
    }

    private static string NormalizeContainerType(string rawType)
    {
        return rawType.Trim().ToUpperInvariant() switch
        {
            "GP" or "DC" => "DC",
            "HC" or "HQ" => "HQ",
            "RH" or "RQ" => "RQ",
            var other => other
        };
    }

    private static void ValidateFlashPointEvidence(DocumentTypeValidationContext context)
    {
        if (!context.DraftRoot.TryGetProperty("goods", out var goodsObj) ||
            goodsObj.ValueKind != JsonValueKind.Object ||
            !goodsObj.TryGetProperty("items", out var itemsEl) ||
            itemsEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        int idx = 0;
        foreach (var item in itemsEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("flashPoint", out var fpField) &&
                fpField.ValueKind == JsonValueKind.Object)
            {
                var status = fpField.TryGetProperty("status", out var stEl) ? stEl.GetString() : null;
                var rawVal = fpField.TryGetProperty("rawValue", out var rvEl) && rvEl.ValueKind == JsonValueKind.String
                    ? rvEl.GetString()?.Trim()
                    : null;

                if (string.Equals(status, "PRESENT", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(rawVal))
                {
                    if (PackagingCodeLeakRegex.IsMatch(rawVal))
                    {
                        context.Issues.Add(new ValidationIssue
                        {
                            ErrorCode = "INVALID_FLASHPOINT_VALUE",
                            Severity = ValidationSeverity.BLOCKING_ERROR,
                            FieldPath = $"goods.items[{idx}].flashPoint",
                            RawValue = rawVal,
                            Message = $"Flashpoint value '{rawVal}' looks like a UN packaging code rather than a temperature."
                        });
                    }
                    else if (fpField.TryGetProperty("evidence", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ev in evArr.EnumerateArray())
                        {
                            var quote = ev.ValueKind == JsonValueKind.Object && ev.TryGetProperty("quote", out var qEl)
                                ? qEl.GetString() ?? string.Empty
                                : string.Empty;

                            if (CrossLineFlashpointQuoteRegex.IsMatch(quote) && !FlashpointKeywordRegex.IsMatch(quote))
                            {
                                context.Issues.Add(new ValidationIssue
                                {
                                    ErrorCode = "SUSPICIOUS_FLASHPOINT_CROSSLINE",
                                    Severity = ValidationSeverity.BLOCKING_ERROR,
                                    FieldPath = $"goods.items[{idx}].flashPoint",
                                    RawValue = rawVal,
                                    Message = $"Flashpoint '{rawVal}' evidence quote ('{quote}') points to a non-flashpoint line (Packing Group/Code or Marine Pollutant)."
                                });
                                break;
                            }
                        }
                    }
                }
            }
            idx++;
        }
    }
}
