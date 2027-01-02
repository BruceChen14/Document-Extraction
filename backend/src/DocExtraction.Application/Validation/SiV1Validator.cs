using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Validation;

/// <summary>
/// SI_V1 domain-specific validation plugin:
/// - ISO 6346 container check digit validation
/// - Configurable SI cross-field rules (duplicate container numbers, max container weight, POL != POD, total gross weight sum check)
/// </summary>
public sealed class SiV1Validator : IDocumentTypeValidator
{
    public const string Key = "si_v1";
    public string PluginKey => Key;

    public void Validate(DocumentTypeValidationContext context)
    {
        var rules = context.RulesOverride ?? LoadRules(context.ConfigProvider, context.Spec.TargetSchema);
        var crossRules = rules.CrossFieldRules;

        if (!context.NormalizedChildGroups.TryGetValue("containers", out var containers))
        {
            return;
        }

        var containerNums = context.ChildNumericValues.TryGetValue("containers", out var cNumList)
            ? cNumList
            : new List<Dictionary<string, double?>>();

        // 1. ISO 6346 Container Check Digit + MaxContainerWeightKg
        for (int i = 0; i < containers.Count; i++)
        {
            var row = containers[i];
            if (row.TryGetValue("containerNo", out var rawNoObj) && rawNoObj is string rawNo && !string.IsNullOrWhiteSpace(rawNo))
            {
                var check = Iso6346ContainerValidator.Validate(rawNo);
                row["containerNo"] = check.Normalized;
                if (!check.IsValid)
                {
                    context.Issues.Add(new ValidationIssue
                    {
                        ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = $"containers.items[{i}].containerNo",
                        RawValue = rawNo,
                        Message = check.ErrorMessage ?? "Invalid container number."
                    });
                }
            }

            if (crossRules.MaxContainerWeightKg.HasValue &&
                i < containerNums.Count &&
                containerNums[i].TryGetValue("grossWeight", out var wtKg) &&
                wtKg.HasValue &&
                wtKg.Value > crossRules.MaxContainerWeightKg.Value)
            {
                var rawWt = row.TryGetValue("grossWeightRaw", out var rw) ? rw?.ToString() : wtKg.Value.ToString();
                context.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "CROSS_FIELD_MISMATCH",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = $"containers.items[{i}].grossWeight",
                    RawValue = rawWt,
                    Message = $"Container weight {wtKg.Value} kg exceeds configured max {crossRules.MaxContainerWeightKg.Value} kg."
                });
            }
        }

        // 2. Duplicate Container Numbers
        if (crossRules.CheckDuplicateContainerNo && containers.Count > 1)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < containers.Count; i++)
            {
                var cNo = containers[i].TryGetValue("containerNo", out var val) ? val as string : null;
                if (string.IsNullOrWhiteSpace(cNo)) continue;
                if (!seen.Add(cNo))
                {
                    context.Issues.Add(new ValidationIssue
                    {
                        ErrorCode = "CROSS_FIELD_MISMATCH",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = $"containers.items[{i}].containerNo",
                        RawValue = cNo,
                        Message = $"Duplicate container number '{cNo}' detected."
                    });
                }
            }
        }

        // 3. POL != POD (ONLY when explicitly enabled)
        if (crossRules.RequirePolNotEqualPod)
        {
            var pol = context.NormalizedData.TryGetValue("portOfLoading", out var polObj) ? polObj as NormalizedPortDto : null;
            var pod = context.NormalizedData.TryGetValue("portOfDischarge", out var podObj) ? podObj as NormalizedPortDto : null;
            if (!string.IsNullOrWhiteSpace(pol?.Unlocode) &&
                !string.IsNullOrWhiteSpace(pod?.Unlocode) &&
                string.Equals(pol.Unlocode, pod.Unlocode, StringComparison.OrdinalIgnoreCase))
            {
                context.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "CROSS_FIELD_MISMATCH",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "portOfDischarge",
                    RawValue = pod.RawValue,
                    Message = $"Port of Loading and Port of Discharge resolve to identical UN/LOCODE '{pol.Unlocode}'."
                });
            }
        }

        // 4. TotalGrossWeight == Sum(containers.grossWeightKg) (ONLY when explicitly enabled)
        if (crossRules.RequireTotalGrossWeightMatchesSum &&
            context.HeaderNumericValues.TryGetValue("totalGrossWeight", out var totalKg) &&
            totalKg.HasValue &&
            containerNums.Count > 0 &&
            containerNums.All(c => c.TryGetValue("grossWeight", out var w) && w.HasValue))
        {
            var sum = containerNums.Sum(c => c["grossWeight"]!.Value);
            if (Math.Abs(sum - totalKg.Value) > crossRules.TotalWeightToleranceKg)
            {
                var rawTotal = context.NormalizedData.TryGetValue("totalGrossWeightRaw", out var rt) ? rt?.ToString() : null;
                context.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "CROSS_FIELD_MISMATCH",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "totalGrossWeight",
                    RawValue = rawTotal,
                    Message = $"TotalGrossWeight ({totalKg.Value} kg) does not equal sum of container weights ({sum} kg)."
                });
            }
        }
    }

    public static SiV1ValidationRulesConfig LoadRules(Interfaces.IExtractionConfigProvider configProvider, string targetSchema)
    {
        var json = configProvider.LoadValidationRulesJson(targetSchema);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<SiV1ValidationRulesConfig>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
                if (parsed != null) return parsed;
            }
            catch
            {
                // fallback to default
            }
        }
        return new SiV1ValidationRulesConfig();
    }
}
