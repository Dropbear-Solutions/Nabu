using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Nabu.Core.Privacy;

/// <summary>PRV-03 (ADR 0042): the check digits that tell a real card, IBAN or ID number from a random run of digits.</summary>
public static class Checksums
{
    /// <summary>The Luhn check of card numbers (and Canadian SINs): 13 to 19 digits for a card.</summary>
    public static bool Luhn(string digits)
    {
        if (string.IsNullOrEmpty(digits) || digits.Any(c => !char.IsAsciiDigit(c)) || digits.Distinct().Count() == 1)
        {
            return false;
        }

        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = digits[digits.Length - 1 - i] - '0';
            if (i % 2 == 1)
            {
                digit *= 2;
                if (digit > 9)
                {
                    digit -= 9;
                }
            }

            sum += digit;
        }

        return sum % 10 == 0;
    }

    /// <summary>ISO 13616: 15 to 34 letters and digits, the country's letters first, and mod 97 equal to 1.</summary>
    public static bool IsIban(string value)
    {
        var iban = new string([.. (value ?? string.Empty).Where(c => c != ' ')]).ToUpperInvariant();
        if (iban.Length is < 15 or > 34 || !char.IsAsciiLetter(iban[0]) || !char.IsAsciiLetter(iban[1]) || !char.IsAsciiDigit(iban[2]) || !char.IsAsciiDigit(iban[3]))
        {
            return false;
        }

        var rearranged = iban[4..] + iban[..4];
        var numeric = new System.Text.StringBuilder();
        foreach (var c in rearranged)
        {
            if (char.IsAsciiDigit(c))
            {
                numeric.Append(c);
            }
            else if (char.IsAsciiLetterUpper(c))
            {
                numeric.Append((c - 'A' + 10).ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                return false;
            }
        }

        return BigInteger.Parse(numeric.ToString(), CultureInfo.InvariantCulture) % 97 == 1;
    }

    /// <summary>Weighted digit sum modulo <paramref name="modulus"/> equal to <paramref name="remainder"/>.</summary>
    public static bool WeightedSum(string digits, int[] weights, int modulus, int remainder = 0)
    {
        ArgumentNullException.ThrowIfNull(digits);
        ArgumentNullException.ThrowIfNull(weights);
        if (digits.Length != weights.Length || digits.Any(c => !char.IsAsciiDigit(c)))
        {
            return false;
        }

        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            sum += (digits[i] - '0') * weights[i];
        }

        return ((sum % modulus) + modulus) % modulus == remainder;
    }
}

/// <summary>A national ID number format: how it looks, and the check that confirms it.</summary>
public sealed record NationalIdFormat(string Name, string Description, Regex Pattern, Func<string, bool> IsValid, bool OnByDefault);

/// <summary>
/// PRV-03: the national ID formats Nabu knows (a configurable list per workspace). Formats with a strong shape or a check
/// letter are on by default; those that are a plain nine-digit number are off, because order numbers and the like would
/// match them too often.
/// </summary>
public static partial class NationalIds
{
    public static IReadOnlyList<NationalIdFormat> Formats { get; } =
    [
        new("us-ssn", "United States Social Security number (123-45-6789)", UsSsn(), _ => true, true),
        new("uk-nino", "United Kingdom National Insurance number (QQ 12 34 56 C)", UkNino(), _ => true, true),
        new("es-dni", "Spain DNI and NIE (12345678Z)", EsDni(), IsSpanishDni, true),
        new("nl-bsn", "Netherlands BSN (nine digits, 11-test)", NineDigits(), v => Checksums.WeightedSum(Digits(v), [9, 8, 7, 6, 5, 4, 3, 2, -1], 11), false),
        new("ca-sin", "Canada Social Insurance number (nine digits, Luhn)", NineDigits(), v => Checksums.Luhn(Digits(v)), false),
        new("au-tfn", "Australia Tax File number (nine digits)", NineDigits(), v => Checksums.WeightedSum(Digits(v), [1, 4, 3, 7, 5, 8, 6, 9, 10], 11), false),
    ];

    public static IReadOnlyList<string> DefaultFormats { get; } = [.. Formats.Where(f => f.OnByDefault).Select(f => f.Name)];

    private static string Digits(string value) => new([.. value.Where(char.IsAsciiDigit)]);

    private static bool IsSpanishDni(string value)
    {
        var text = value.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        var number = text[..^1];
        if (number.Length == 8 && number[0] is 'X' or 'Y' or 'Z')
        {
            number = (number[0] - 'X').ToString(CultureInfo.InvariantCulture) + number[1..];
        }

        return number.Length == 8 && number.All(char.IsAsciiDigit)
            && "TRWAGMYFPDXBNJZSQVHLCKE"[int.Parse(number, CultureInfo.InvariantCulture) % 23] == text[^1];
    }

    [GeneratedRegex(@"(?<![\w-])(?!000|666|9\d\d)\d{3}-(?!00)\d{2}-(?!0000)\d{4}(?![\w-])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex UsSsn();

    [GeneratedRegex(@"(?<![\w])(?!BG|GB|NK|KN|TN|NT|ZZ)[A-CEGHJ-PR-TW-Z][A-CEGHJ-NPR-TW-Z] ?\d{2} ?\d{2} ?\d{2} ?[A-D](?![\w])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex UkNino();

    [GeneratedRegex(@"(?<![\w])[XYZ0-9]\d{7}[ \-]?[A-Za-z](?![\w])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex EsDni();

    [GeneratedRegex(@"(?<![\w-])\d{3}[ \-]?\d{3}[ \-]?\d{3}(?![\w-])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex NineDigits();
}
