using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;
using Nabu.Core.Privacy;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Privacy;

/// <summary>A rule's name and value as they are stored, or why they cannot be (by field: <c>name</c>, <c>value</c>).</summary>
public sealed record RuleCheck(string Name, string Value, IReadOnlyDictionary<string, string> Errors);

/// <summary>
/// PRV-03, PRV-05 and PRV-07 (ADR 0042, ADR 0043): the checks on what Owners and Admins enter on the redaction page or
/// through the API, with the reasons in the request's language. A pattern must compile as a .NET regular expression
/// (<see cref="SensitiveText.TryCompile(string?, out Regex?, out RegexParseException?)"/>); a CSS selector, which the
/// browser extension blurs (PRV-05, ADR 0047), cannot hold braces or angle brackets; a window or control name, for the
/// desktop recorder (ADR 0068), is plain text; a blocked or allowed site (CAP-16, ADR 0046) is a host or <c>*.</c> and a host, kept in the
/// form <see cref="SitePatterns"/> matches. Nothing may hold line breaks or other control characters.
/// </summary>
public static class RedactionChecks
{
    /// <summary>What a CSS selector cannot contain: it is matched by the extension, never put in a style sheet or a page.</summary>
    public static readonly char[] SelectorForbidden = ['{', '}', '<', '>'];

    /// <summary>
    /// A rule kind named as the API names it (<c>Pattern</c>, <c>CssSelector</c>, <c>WindowName</c>, <c>BlockedSite</c>,
    /// <c>AllowedSite</c>, <c>ControlName</c>, in any case).
    /// </summary>
    public static bool TryParseKind(string? value, out RedactionRuleKind kind) => TryParseName(value, out kind);

    /// <summary>An originals policy named as the API names it (<c>KeepForAdmins</c>, <c>KeepNone</c>, in any case).</summary>
    public static bool TryParsePolicy(string? value, out OriginalsPolicy policy) => TryParseName(value, out policy);

    /// <summary>PRV-07: the review time is a whole number of days, from one to <see cref="Workspace.MaxRedactionReviewDays"/>.</summary>
    public static bool IsReviewDays(int days) => days is >= 1 and <= Workspace.MaxRedactionReviewDays;

    /// <summary>
    /// PRV-03: the national ID formats named, each once, in the order of <see cref="NationalIds.Formats"/>, whatever case
    /// they are written in. <paramref name="unknown"/> is the first name that is not a format Nabu knows.
    /// </summary>
    public static IReadOnlyList<string> NormalizeFormats(IEnumerable<string?> names, out string? unknown)
    {
        ArgumentNullException.ThrowIfNull(names);
        var named = names.Select(n => n?.Trim() ?? string.Empty).ToList();
        unknown = named.FirstOrDefault(n => !NationalIds.Formats.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)));
        return [.. NationalIds.Formats.Where(f => named.Contains(f.Name, StringComparer.OrdinalIgnoreCase)).Select(f => f.Name)];
    }

    /// <summary>A rule's name with its spaces collapsed; null when it is empty, too long or holds control characters.</summary>
    public static string? CleanName(string? name)
    {
        var clean = string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length is > 0 and <= RedactionRule.NameMaxLength && !clean.Any(char.IsControl) ? clean : null;
    }

    public static string NameError(IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        return l["Enter a name of up to {0} characters.", RedactionRule.NameMaxLength];
    }

    /// <summary>A new rule's name and value, checked for its kind.</summary>
    public static RuleCheck CheckRule(RedactionRuleKind kind, string? name, string? value, IStringLocalizer l)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var clean = CleanName(name);
        if (clean is null)
        {
            errors["name"] = NameError(l);
        }

        var (checkedValue, error) = CheckValue(kind, value, l);
        if (error is not null)
        {
            errors["value"] = error;
        }

        return new RuleCheck(clean ?? string.Empty, checkedValue ?? string.Empty, errors);
    }

    /// <summary>
    /// A rule's value as it is stored, or why it cannot be used. A pattern is kept exactly as typed (a space in it
    /// matters); a CSS selector and a window or control name lose the spaces around them; a site is kept as a host in lower case,
    /// with <c>*.</c> before it for every host under it (from a web address, only its host is kept).
    /// </summary>
    public static (string? Value, string? Error) CheckValue(RedactionRuleKind kind, string? value, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        var text = kind == RedactionRuleKind.Pattern ? value ?? string.Empty : (value ?? string.Empty).Trim();
        var site = kind is RedactionRuleKind.BlockedSite or RedactionRuleKind.AllowedSite;
        if (string.IsNullOrWhiteSpace(text) || text.Length > RedactionRule.ValueMaxLength)
        {
            return (null, kind switch
            {
                RedactionRuleKind.Pattern => l["Enter a pattern of up to {0} characters.", RedactionRule.ValueMaxLength],
                RedactionRuleKind.CssSelector => l["Enter a CSS selector of up to {0} characters.", RedactionRule.ValueMaxLength],
                _ when site => SiteError(l),
                RedactionRuleKind.ControlName => l["Enter a control name of up to {0} characters.", RedactionRule.ValueMaxLength],
                _ => l["Enter a window name of up to {0} characters.", RedactionRule.ValueMaxLength],
            });
        }

        if (text.Any(char.IsControl))
        {
            return (null, l["Remove the line breaks and other control characters."]);
        }

        if (site)
        {
            // CAP-16 (ADR 0046): stored as the extension matches it.
            return SitePatterns.TryNormalize(text, out var pattern) ? (pattern, null) : (null, SiteError(l));
        }

        if (kind == RedactionRuleKind.Pattern && !SensitiveText.TryCompile(text, out _, out var parseError))
        {
            return (null, PatternError(parseError, l));
        }

        if (kind == RedactionRuleKind.CssSelector && text.IndexOfAny(SelectorForbidden) >= 0)
        {
            return (null, l["A CSS selector cannot contain {0}.", string.Join(' ', SelectorForbidden)]);
        }

        return (text, null);
    }

    /// <summary>CAP-16: what a blocked or allowed site looks like.</summary>
    public static string SiteError(IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        return l["Enter a site such as bank.example, or *.bank.example for it and every site under it."];
    }

    /// <summary>Why a pattern is not a .NET regular expression, in the request's language, and near which character.</summary>
    public static string PatternError(RegexParseException? error, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        string reason = error?.Error switch
        {
            RegexParseError.InsufficientClosingParentheses => l["A ( has no closing )."],
            RegexParseError.InsufficientOpeningParentheses => l["A ) has no opening (."],
            RegexParseError.UnterminatedBracket => l["A [ has no closing ]."],
            RegexParseError.QuantifierAfterNothing => l["A *, + or ? has nothing before it to repeat."],
            RegexParseError.NestedQuantifiersNotParenthesized => l["Two repeats follow each other, such as a**; put the first in a group, such as (a*)*."],
            RegexParseError.UnescapedEndingBackslash => l["The pattern ends with a backslash that escapes nothing."],
            RegexParseError.UnrecognizedEscape => l["A backslash comes before a character that has no meaning after one."],
            RegexParseError.ReversedCharacterRange => l["A range such as [z-a] runs backwards."],
            RegexParseError.ReversedQuantifierRange => l["A repeat such as a{5,2} has its minimum above its maximum."],
            RegexParseError.InvalidGroupingConstruct => l["A group starting with (? is not one .NET knows."],
            RegexParseError.UndefinedNamedReference or RegexParseError.UndefinedNumberedReference => l["A back-reference names a group the pattern does not have."],
            RegexParseError.UnrecognizedUnicodeProperty or RegexParseError.InvalidUnicodePropertyEscape or RegexParseError.MalformedUnicodePropertyEscape =>
                l["A Unicode category such as \\p{L} is not one .NET knows."],
            _ => l["This is not a .NET regular expression."],
        };
        return error is null ? reason : l["{0} The problem is near character {1}.", reason, error.Offset.ToString(CultureInfo.CurrentCulture)];
    }

    /// <summary>An enum value by one of its names (never a number or a list of names), in any case.</summary>
    private static bool TryParseName<T>(string? value, out T result)
        where T : struct, Enum
    {
        result = default;
        var name = value?.Trim();
        return !string.IsNullOrEmpty(name) && name.All(char.IsAsciiLetter)
            && Enum.TryParse(name, ignoreCase: true, out result) && Enum.IsDefined(result);
    }
}
