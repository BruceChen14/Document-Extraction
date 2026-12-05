using System.Text.RegularExpressions;

namespace DocExtraction.Application.Validation;

public static class Iso6346ContainerValidator
{
    private static readonly Regex FormatRegex = new(@"^[A-Z]{4}\d{7}$", RegexOptions.Compiled);

    // ISO 6346 letter-to-number table (multiples of 11 skipped: 11, 22, 33)
    private static readonly Dictionary<char, int> LetterValues = new()
    {
        ['A'] = 10, ['B'] = 12, ['C'] = 13, ['D'] = 14, ['E'] = 15,
        ['F'] = 16, ['G'] = 17, ['H'] = 18, ['I'] = 19, ['J'] = 20,
        ['K'] = 21, ['L'] = 23, ['M'] = 24, ['N'] = 25, ['O'] = 26,
        ['P'] = 27, ['Q'] = 28, ['R'] = 29, ['S'] = 30, ['T'] = 31,
        ['U'] = 32, ['V'] = 34, ['W'] = 35, ['X'] = 36, ['Y'] = 37,
        ['Z'] = 38
    };

    public static string Normalize(string rawContainerNo)
    {
        if (string.IsNullOrWhiteSpace(rawContainerNo))
        {
            return "";
        }

        // Remove common visual separators (spaces, hyphens) and uppercase
        return Regex.Replace(rawContainerNo.Trim().ToUpperInvariant(), @"[\s\-]+", "");
    }

    public static (bool IsValid, string Normalized, string? ErrorMessage) Validate(string rawContainerNo)
    {
        var normalized = Normalize(rawContainerNo);
        if (!FormatRegex.IsMatch(normalized))
        {
            return (false, normalized, $"Container number '{rawContainerNo}' does not match ISO 6346 format (4 letters + 7 digits).");
        }

        var expectedCheckDigit = CalculateCheckDigit(normalized[..10]);
        var actualCheckDigit = normalized[10] - '0';

        if (actualCheckDigit != expectedCheckDigit)
        {
            return (false, normalized, $"Container number '{normalized}' failed ISO 6346 check digit verification (expected {expectedCheckDigit}, got {actualCheckDigit}).");
        }

        return (true, normalized, null);
    }

    public static int CalculateCheckDigit(string firstTenChars)
    {
        if (string.IsNullOrEmpty(firstTenChars) || firstTenChars.Length != 10)
        {
            throw new ArgumentException("ISO 6346 check digit calculation requires exactly 10 characters.", nameof(firstTenChars));
        }

        var upper = firstTenChars.ToUpperInvariant();
        int sum = 0;

        for (int i = 0; i < 10; i++)
        {
            char ch = upper[i];
            int val;
            if (i < 4)
            {
                if (!LetterValues.TryGetValue(ch, out val))
                {
                    throw new ArgumentException($"Invalid owner code letter '{ch}' at position {i}.");
                }
            }
            else
            {
                if (ch < '0' || ch > '9')
                {
                    throw new ArgumentException($"Invalid serial digit '{ch}' at position {i}.");
                }
                val = ch - '0';
            }

            sum += val * (1 << i); // 2^i
        }

        return (sum % 11) % 10;
    }
}
