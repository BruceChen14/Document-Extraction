using System.Globalization;
using System.Text.RegularExpressions;

namespace DocExtraction.Application.Validation;

public sealed record ParsedNumericResult(bool Success, double? Value, string? Unit, string? ErrorMessage);
public sealed record ParsedDateResult(bool Success, string? IsoDate, string? ErrorMessage);

/// <summary>
/// Built-in deterministic value parsers for V2 declarative spec.json field data types:
/// dimension_cm, temperature_c, number, date (weight_kg reuses WeightParser).
/// </summary>
public static class BuiltInValueParsers
{
    private static readonly Regex DimensionRegex = new(
        @"^\s*(?<num>[-+]?\d[\d,]*(?:\.\d+)?)\s*(?<unit>cm|cms|centimeter|centimeters|mm|millimeter|millimeters|m|meter|meters|metre|metres|in|inch|inches|""|ft|feet|foot|')\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TemperatureRegex = new(
        @"^\s*(?<num>[-+]?\d[\d,]*(?:\.\d+)?)\s*(?:°|deg\.?|degrees?)?\s*(?<unit>c|celsius|f|fahrenheit)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] SupportedDateFormats =
    {
        "yyyy-MM-dd",
        "yyyy/MM/dd",
        "dd/MM/yyyy",
        "dd-MM-yyyy",
        "MM/dd/yyyy",
        "dd MMM yyyy",
        "d MMM yyyy",
        "dd-MMM-yyyy",
        "d-MMM-yyyy",
        "MMM dd, yyyy",
        "MMM d, yyyy",
        "MMMM dd, yyyy",
        "MMMM d, yyyy",
        "yyyyMMdd"
    };

    public static ParsedNumericResult ParseDimensionCm(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return new ParsedNumericResult(false, null, null, "Dimension value is empty.");
        }

        var match = DimensionRegex.Match(rawValue.Trim());
        if (!match.Success)
        {
            return new ParsedNumericResult(false, null, null,
                $"Dimension '{rawValue}' must include a numeric value and unit (cm, mm, m, in, ft).");
        }

        var numStr = match.Groups["num"].Value.Replace(",", "");
        if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0)
        {
            return new ParsedNumericResult(false, null, null, $"Invalid non-negative dimension number in '{rawValue}'.");
        }

        var unit = match.Groups["unit"].Value.ToLowerInvariant();
        double cm = unit switch
        {
            "cm" or "cms" or "centimeter" or "centimeters" => value,
            "mm" or "millimeter" or "millimeters" => value / 10.0,
            "m" or "meter" or "meters" or "metre" or "metres" => value * 100.0,
            "in" or "inch" or "inches" or "\"" => value * 2.54,
            "ft" or "feet" or "foot" or "'" => value * 30.48,
            _ => -1
        };

        if (cm < 0)
        {
            return new ParsedNumericResult(false, null, null, $"Unsupported dimension unit '{unit}'.");
        }

        return new ParsedNumericResult(true, Math.Round(cm, 2), "cm", null);
    }

    public static ParsedNumericResult ParseTemperatureC(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return new ParsedNumericResult(false, null, null, "Temperature value is empty.");
        }

        var match = TemperatureRegex.Match(rawValue.Trim());
        if (!match.Success)
        {
            return new ParsedNumericResult(false, null, null,
                $"Temperature '{rawValue}' must specify a number and unit (°C / C or °F / F).");
        }

        var numStr = match.Groups["num"].Value.Replace(",", "");
        if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return new ParsedNumericResult(false, null, null, $"Invalid temperature number in '{rawValue}'.");
        }

        var unit = match.Groups["unit"].Value.ToLowerInvariant();
        double celsius = unit is "c" or "celsius"
            ? value
            : (value - 32.0) * 5.0 / 9.0;

        return new ParsedNumericResult(true, Math.Round(celsius, 2), "C", null);
    }

    public static ParsedNumericResult ParseNumber(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return new ParsedNumericResult(false, null, null, "Numeric value is empty.");
        }

        var cleaned = rawValue.Trim().Replace(",", "");
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return new ParsedNumericResult(false, null, null, $"'{rawValue}' is not a valid number.");
        }

        return new ParsedNumericResult(true, value, null, null);
    }

    public static ParsedDateResult ParseDate(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return new ParsedDateResult(false, null, "Date value is empty.");
        }

        var trimmed = rawValue.Trim();
        if (DateTime.TryParseExact(trimmed, SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            return new ParsedDateResult(true, exact.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), null);
        }

        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return new ParsedDateResult(true, parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), null);
        }

        return new ParsedDateResult(false, null, $"'{rawValue}' could not be parsed as a valid date.");
    }
}
