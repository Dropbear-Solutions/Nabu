using System.Text.RegularExpressions;

namespace Nabu.Core.Guides;

/// <summary>
/// LIB-02: turns what a person types into the search box into plain words. Only letters and digits survive, so no
/// input can change the meaning of the full-text query (quotes, <c>*</c>, <c>AND</c>/<c>NEAR</c> operators, brackets
/// and <c>LIKE</c> wildcards are all just separators or ordinary words).
/// </summary>
public static partial class SearchTerms
{
    /// <summary>Longest search text read; the rest is ignored.</summary>
    public const int MaxInputLength = 200;

    /// <summary>At most this many words are used; a guide must contain all of them.</summary>
    public const int MaxTerms = 8;

    /// <summary>Longer words are cut, which still matches as a prefix.</summary>
    public const int MaxTermLength = 64;

    /// <summary>The distinct words of <paramref name="input"/>, in order; empty when there is nothing to search for.</summary>
    public static IReadOnlyList<string> Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return [];
        }

        var text = input.Length > MaxInputLength ? input[..MaxInputLength] : input;
        var terms = new List<string>();
        foreach (Match match in Word().Matches(text))
        {
            var term = match.Value.Length > MaxTermLength ? match.Value[..MaxTermLength] : match.Value;
            if (!terms.Contains(term, StringComparer.OrdinalIgnoreCase))
            {
                terms.Add(term);
                if (terms.Count == MaxTerms)
                {
                    break;
                }
            }
        }

        return terms;
    }

    /// <summary>The words joined by single spaces: how the search is shown back to the person.</summary>
    public static string Normalize(string? input) => string.Join(' ', Parse(input));

    /// <summary>A SQL Server full-text condition matching words that start with <paramref name="term"/>.</summary>
    public static string ToPrefixCondition(string term)
    {
        ArgumentException.ThrowIfNullOrEmpty(term);
        if (!Word().IsMatch(term) || Word().Match(term).Length != term.Length)
        {
            throw new ArgumentException("A search term contains only letters and digits.", nameof(term));
        }

        return $"\"{term}*\"";
    }

    /// <summary>A <c>LIKE</c> pattern matching <paramref name="term"/> anywhere, with <c>\</c> as the escape character.</summary>
    public static string ToLikePattern(string term)
    {
        ArgumentException.ThrowIfNullOrEmpty(term);
        var escaped = term.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal);
        return $"%{escaped}%";
    }

    // Letters (including combining marks, so accented words stay whole) and digits.
    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
