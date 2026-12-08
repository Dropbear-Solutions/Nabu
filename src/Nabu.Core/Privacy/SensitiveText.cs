using System.Text.RegularExpressions;

namespace Nabu.Core.Privacy;

/// <summary>PRV-03 (ADR 0042): what a detector found. Stored as text in step views: never rename a member.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<RedactionKind>))]
public enum RedactionKind
{
    Email,
    Phone,
    CardNumber,
    Iban,
    NationalId,
    ApiKey,

    /// <summary>PRV-05: a workspace's own pattern.</summary>
    Custom,

    /// <summary>PRV-02: drawn by a person.</summary>
    Manual,
}

/// <summary>A piece of text a detector found: where it is, what it is, and for national IDs and custom rules, which one.</summary>
public sealed record TextMatch(int Start, int Length, RedactionKind Kind, string? Detail = null)
{
    public int End => Start + Length;
}

/// <summary>A workspace's own pattern (PRV-05), already checked to compile.</summary>
public sealed record CustomPattern(Guid RuleId, string Pattern);

/// <summary>
/// PRV-05: a detector, or a workspace's own pattern, that ran out of time on a piece of text and so found nothing in it.
/// <see cref="Detail"/> names the national ID format or the custom pattern's rule, as in <see cref="TextMatch"/>.
/// </summary>
public sealed record DetectorTimeout(RedactionKind Kind, string? Detail = null);

/// <summary>
/// PRV-03 (ADR 0042): which detectors run. <see cref="NationalIdFormats"/> names formats from
/// <see cref="NationalIds.Formats"/>; <see cref="CustomPatterns"/> are the workspace's own regular expressions.
/// </summary>
public sealed record DetectionOptions
{
    public static DetectionOptions Default { get; } = new();

    public bool Emails { get; init; } = true;

    public bool Phones { get; init; } = true;

    public bool CardNumbers { get; init; } = true;

    public bool Ibans { get; init; } = true;

    public bool ApiKeys { get; init; } = true;

    /// <summary>The formats with a strong shape or a check letter are on by default; nine-digit numbers are not.</summary>
    public IReadOnlyList<string> NationalIdFormats { get; init; } = NationalIds.DefaultFormats;

    public IReadOnlyList<CustomPattern> CustomPatterns { get; init; } = [];
}

/// <summary>
/// PRV-03, PRV-05 and PRV-06 (ADR 0042): finds sensitive text: email addresses, phone numbers, card numbers (Luhn check),
/// IBANs (mod-97 check), national ID numbers (each format's own check), API keys and tokens (known prefixes, and long
/// random-looking strings), and a workspace's own patterns. Matches never overlap: where two detectors find the same
/// text, the more specific one wins. Every regular expression has a time limit, so a slow pattern (a custom one, or
/// unusual text) finds nothing rather than holding up the pipeline.
/// </summary>
public static partial class SensitiveText
{
    /// <summary>The time each pattern may take on one piece of text.</summary>
    public static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>What masked text reads as in step instructions and typed values (PRV-06).</summary>
    public const string Mask = "••••••";

    public static IReadOnlyList<TextMatch> Find(string? text, DetectionOptions? options = null) => Find(text, options, timeouts: null);

    /// <summary>
    /// As <see cref="Find(string?, DetectionOptions?)"/>; each detector or custom pattern that runs out of time on this
    /// text, and so finds nothing in it, is added once to <paramref name="timeouts"/> (the pattern tester shows them, PRV-05).
    /// </summary>
    public static IReadOnlyList<TextMatch> Find(string? text, DetectionOptions? options, ICollection<DetectorTimeout>? timeouts)
    {
        options ??= DetectionOptions.Default;
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        // Most specific first: a card number is not also a phone number.
        var found = new List<TextMatch>();
        if (options.ApiKeys)
        {
            Add(found, ApiKeysIn(text, timeouts));
        }

        if (options.Emails)
        {
            Add(found, Matches(EmailPattern(), text, timeouts, RedactionKind.Email).Select(m => new TextMatch(m.Index, m.Length, RedactionKind.Email)));
        }

        if (options.Ibans)
        {
            Add(found, Matches(IbanPattern(), text, timeouts, RedactionKind.Iban).Where(m => Checksums.IsIban(m.Value)).Select(m => new TextMatch(m.Index, m.Length, RedactionKind.Iban)));
        }

        if (options.CardNumbers)
        {
            Add(found, Matches(CardPattern(), text, timeouts, RedactionKind.CardNumber).Where(m => Checksums.Luhn(Digits(m.Value))).Select(m => new TextMatch(m.Index, m.Length, RedactionKind.CardNumber)));
        }

        foreach (var format in NationalIds.Formats.Where(f => options.NationalIdFormats.Contains(f.Name, StringComparer.OrdinalIgnoreCase)))
        {
            Add(found, Matches(format.Pattern, text, timeouts, RedactionKind.NationalId, format.Name).Where(m => format.IsValid(m.Value)).Select(m => new TextMatch(m.Index, m.Length, RedactionKind.NationalId, format.Name)));
        }

        foreach (var custom in options.CustomPatterns)
        {
            if (TryCompile(custom.Pattern, out var regex))
            {
                var rule = custom.RuleId.ToString("D");
                Add(found, Matches(regex!, text, timeouts, RedactionKind.Custom, rule).Where(m => m.Length > 0).Select(m => new TextMatch(m.Index, m.Length, RedactionKind.Custom, rule)));
            }
        }

        if (options.Phones)
        {
            Add(found, Matches(PhonePattern(), text, timeouts, RedactionKind.Phone).Where(m => IsPhone(m.Value)).Select(m => new TextMatch(m.Index, m.Length, RedactionKind.Phone)));
        }

        return [.. found.OrderBy(m => m.Start)];
    }

    /// <summary>PRV-06: the text with every match replaced by <see cref="Mask"/>.</summary>
    public static string MaskText(string? text, DetectionOptions? options = null) =>
        string.IsNullOrEmpty(text) ? text ?? string.Empty : MaskMatches(text, Find(text, options));

    /// <summary>
    /// PRV-06: <paramref name="text"/> with each of <paramref name="matches"/> replaced by <see cref="Mask"/>. The matches
    /// are those <see cref="Find(string?, DetectionOptions?)"/> returns for this text: in order, never overlapping.
    /// </summary>
    public static string MaskMatches(string text, IReadOnlyList<TextMatch> matches)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(matches);
        if (matches.Count == 0)
        {
            return text;
        }

        var masked = new System.Text.StringBuilder(text.Length);
        var position = 0;
        foreach (var match in matches)
        {
            masked.Append(text, position, match.Start - position).Append(Mask);
            position = match.End;
        }

        return masked.Append(text, position, text.Length - position).ToString();
    }

    /// <summary>PRV-05: whether a custom pattern compiles; it is matched case-insensitively, with a time limit.</summary>
    public static bool TryCompile(string? pattern, out Regex? regex) => TryCompile(pattern, out regex, out _);

    /// <summary>
    /// PRV-05: as <see cref="TryCompile(string?, out Regex?)"/>, with why a pattern does not compile: the parser's error and
    /// where it is (null when it compiles, or is empty or longer than <see cref="RedactionRule.ValueMaxLength"/>).
    /// </summary>
    public static bool TryCompile(string? pattern, out Regex? regex, out RegexParseException? error)
    {
        regex = null;
        error = null;
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > RedactionRule.ValueMaxLength)
        {
            return false;
        }

        try
        {
            regex = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, PatternTimeout);
            return true;
        }
        catch (RegexParseException ex)
        {
            error = ex;
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void Add(List<TextMatch> found, IEnumerable<TextMatch> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!found.Any(f => f.Start < candidate.End && candidate.Start < f.End))
            {
                found.Add(candidate);
            }
        }
    }

    /// <summary>The matches of a pattern; none if it runs out of time on this text, which is added to <paramref name="timeouts"/>.</summary>
    private static List<Match> Matches(Regex regex, string text, ICollection<DetectorTimeout>? timeouts, RedactionKind kind, string? detail = null)
    {
        try
        {
            return [.. regex.Matches(text).Cast<Match>()];
        }
        catch (RegexMatchTimeoutException)
        {
            var timeout = new DetectorTimeout(kind, detail);
            if (timeouts is not null && !timeouts.Contains(timeout))
            {
                timeouts.Add(timeout);
            }

            return [];
        }
    }

    private static string Digits(string value) => new([.. value.Where(char.IsAsciiDigit)]);

    /// <summary>
    /// Eight to fifteen digits (E.164 allows fifteen), not all the same, and not something else made of digits that
    /// screens often show: a date, an IP address or a version number.
    /// </summary>
    private static bool IsPhone(string value)
    {
        // Phone numbers on screens are written with a + or 00, or grouped with spaces, dashes, dots or brackets: a bare
        // run of digits is more often an order or customer number. Without the international prefix, at most 12 digits.
        var trimmed = value.Trim();
        var international = trimmed.StartsWith('+') || trimmed.StartsWith("00", StringComparison.Ordinal);
        var formatted = trimmed.Any(c => c is ' ' or '-' or '.' or '(' or ')');
        var digits = Digits(value);
        if (!(international || formatted) || digits.Length < 8 || digits.Length > (international ? 15 : 12) || digits.Distinct().Count() <= 2
            || DatePattern().IsMatch(trimmed) || IpAddressPattern().IsMatch(trimmed))
        {
            return false;
        }

        // Dots separate phone numbers only in groups of two to four digits (01.23.45.67.89, 555.123.4567).
        var dotted = value.Trim().Split('.');
        return dotted.Length == 1 || dotted.All(group => Digits(group).Length is >= 2 and <= 4 || (group.Trim().StartsWith('+') && Digits(group).Length <= 4));
    }

    private static IEnumerable<TextMatch> ApiKeysIn(string text, ICollection<DetectorTimeout>? timeouts)
    {
        foreach (var match in Matches(KnownKeyPattern(), text, timeouts, RedactionKind.ApiKey))
        {
            yield return new TextMatch(match.Index, match.Length, RedactionKind.ApiKey);
        }

        foreach (var match in Matches(TokenCandidate(), text, timeouts, RedactionKind.ApiKey))
        {
            if (LooksRandom(match.Value))
            {
                yield return new TextMatch(match.Index, match.Length, RedactionKind.ApiKey);
            }
        }
    }

    /// <summary>
    /// A long run of letters and digits, mixed, with high entropy (over 3.5 bits a character), that is not a GUID or a
    /// plain word: how secrets without a known prefix look on a screen.
    /// </summary>
    internal static bool LooksRandom(string value)
    {
        if (value.Length < 24 || GuidPattern().IsMatch(value) || !value.Any(char.IsAsciiDigit) || !value.Any(char.IsAsciiLetter))
        {
            return false;
        }

        if (!value.Any(char.IsAsciiLetterUpper) && !value.Any(c => c is '+' or '/' or '_' or '-'))
        {
            // Lower case and digits only is a hex hash or an ID at most once it is long; still a secret when long enough.
            if (value.Length < 32)
            {
                return false;
            }
        }

        var counts = value.GroupBy(c => c).Select(g => (double)g.Count() / value.Length);
        var entropy = -counts.Sum(p => p * Math.Log2(p));
        return entropy >= 3.5;
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]{1,64}@[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?)*\.[A-Za-z]{2,24}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"(?<![\w+])(?:\+|00)?\(?\d[\d\s().\-]{6,20}\d(?![\w])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex PhonePattern();

    [GeneratedRegex(@"^(?:\d{4}[./\-]\d{1,2}[./\-]\d{1,2}|\d{1,2}[./\-]\d{1,2}[./\-]\d{2,4})(?:\s+\d{1,2})?$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"^\d{1,3}(?:\.\d{1,3}){3}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex IpAddressPattern();

    [GeneratedRegex(@"(?<![\w])\d(?:[ \-]?\d){12,18}(?![\w])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex CardPattern();

    [GeneratedRegex(@"(?<![\w])[A-Z]{2}\d{2}(?:[ ]?[A-Z0-9]){11,30}(?![\w])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex IbanPattern();

    // AWS, GitHub, GitLab, Slack, Stripe, OpenAI, Anthropic, Google, Nabu's own tokens, JSON Web Tokens and PEM keys.
    [GeneratedRegex(
        @"(?:A(?:KIA|SIA)[0-9A-Z]{16})"
        + @"|(?:gh[pousr]_[A-Za-z0-9]{30,255})|(?:github_pat_[A-Za-z0-9_]{40,255})|(?:glpat-[A-Za-z0-9_\-]{20,})"
        + @"|(?:xox[abposr]-[A-Za-z0-9\-]{10,})"
        + @"|(?:(?:sk|rk|pk)_(?:live|test)_[A-Za-z0-9]{16,})"
        + @"|(?:sk-(?:ant-|proj-)?[A-Za-z0-9_\-]{20,})"
        + @"|(?:AIza[0-9A-Za-z_\-]{35})"
        + @"|(?:nabu_(?:pat|key)_[A-Za-z0-9_\-]{43})"
        + @"|(?:eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})"
        + @"|(?:-----BEGIN [A-Z ]*PRIVATE KEY-----)",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex KnownKeyPattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9+/_\-])[A-Za-z0-9+/_\-]{24,200}={0,2}(?![A-Za-z0-9+/_\-])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex TokenCandidate();

    [GeneratedRegex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex GuidPattern();
}
