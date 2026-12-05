using System.Globalization;
using System.Text.RegularExpressions;
using DocExtraction.Application.DTOs;

namespace DocExtraction.Application.Validation;

public static class WeightParser
{
    private const double PoundsToKg = 0.45359237;
    private const double MetricTonToKg = 1000.0;

    // Matches e.g. "18500 KGS", "18,500.50 KG", "40000 LBS", "18.5 MT"
    private static readonly Regex WeightRegex = new(
        @"^\s*([0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)?|[0-9]+(?:\.[0-9]+)?)\s*([A-Za-z\.]+)?\s*$",
        RegexOptions.Compiled);

    public static WeightParseResult Parse(string? rawWeight)
    {
        if (string.IsNullOrWhiteSpace(rawWeight))
        {
            return new WeightParseResult
            {
                Success = false,
                ErrorMessage = "Weight value is empty."
            };
        }

        var match = WeightRegex.Match(rawWeight.Trim());
        if (!match.Success)
        {
            return new WeightParseResult
            {
                Success = false,
                ErrorMessage = $"Unable to parse weight value and unit from '{rawWeight}'."
            };
        }

        var numText = match.Groups[1].Value.Replace(",", "");
        if (!double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out var numericValue))
        {
            return new WeightParseResult
            {
                Success = false,
                ErrorMessage = $"Invalid numeric weight '{numText}' in '{rawWeight}'."
            };
        }

        if (numericValue <= 0)
        {
            return new WeightParseResult
            {
                Success = false,
                ErrorMessage = $"Weight must be greater than 0 (got {numericValue} from '{rawWeight}')."
            };
        }

        var rawUnit = (match.Groups[2].Value ?? "").Trim().TrimEnd('.').ToUpperInvariant();
        if (string.IsNullOrEmpty(rawUnit))
        {
            return new WeightParseResult
            {
                Success = false,
                ErrorMessage = $"Missing weight unit in '{rawWeight}'. Explicit unit (e.g. KG, KGS, LBS, MT) is required."
            };
        }

        double multiplier;
        string normalizedUnit;

        switch (rawUnit)
        {
            case "KG":
            case "KGS":
            case "KILO":
            case "KILOS":
            case "KILOGRAM":
            case "KILOGRAMS":
                multiplier = 1.0;
                normalizedUnit = "KG";
                break;

            case "LB":
            case "LBS":
            case "POUND":
            case "POUNDS":
                multiplier = PoundsToKg;
                normalizedUnit = "LB";
                break;

            case "MT":
            case "MTS":
            case "T":
            case "TON":
            case "TONS":
            case "TONNE":
            case "TONNES":
                multiplier = MetricTonToKg;
                normalizedUnit = "MT";
                break;

            default:
                return new WeightParseResult
                {
                    Success = false,
                    ErrorMessage = $"Unsupported weight unit '{rawUnit}' in '{rawWeight}'."
                };
        }

        var weightKg = Math.Round(numericValue * multiplier, 3, MidpointRounding.AwayFromZero);

        return new WeightParseResult
        {
            Success = true,
            OriginalNumber = numericValue,
            NormalizedUnit = normalizedUnit,
            WeightKg = weightKg
        };
    }
}
