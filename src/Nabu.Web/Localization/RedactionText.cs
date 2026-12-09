using Microsoft.Extensions.Localization;
using Nabu.Core.Privacy;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-01 (ADR 0029): the words shown for what the redaction detectors find, the kinds of rules and the national ID
/// formats (PRV-03, PRV-05). Each is a literal key, so the resource file lists it.
/// </summary>
public static class RedactionText
{
    /// <summary>What found something to mask: a detector, a national ID format, one of the workspace's rules, or the pattern being tried.</summary>
    public static string Found(this IStringLocalizer l, RedactionKind kind, string? detail, string? ruleName)
    {
        ArgumentNullException.ThrowIfNull(l);
        return kind switch
        {
            RedactionKind.Email => l["Email address"],
            RedactionKind.Phone => l["Phone number"],
            RedactionKind.CardNumber => l["Card number"],
            RedactionKind.Iban => l["IBAN"],
            RedactionKind.NationalId when detail is not null => l["National ID number ({0})", detail],
            RedactionKind.NationalId => l["National ID number"],
            RedactionKind.ApiKey => l["API key or secret"],
            RedactionKind.Custom when ruleName is not null => l["Rule “{0}”", ruleName],
            RedactionKind.Custom => l["The pattern being tried"],
            _ => kind.ToString(),
        };
    }

    public static string RuleKind(this IStringLocalizer l, RedactionRuleKind kind)
    {
        ArgumentNullException.ThrowIfNull(l);
        return kind switch
        {
            RedactionRuleKind.Pattern => l["Pattern"],
            RedactionRuleKind.CssSelector => l["CSS selector"],
            RedactionRuleKind.BlockedSite => l["Blocked site"],
            RedactionRuleKind.AllowedSite => l["Allowed site"],
            RedactionRuleKind.ControlName => l["Control name"],
            _ => l["Window name"],
        };
    }

    /// <summary>A national ID format's country, name and shape; the English description for a format added since.</summary>
    public static string NationalIdFormat(this IStringLocalizer l, NationalIdFormat format)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(format);
        return format.Name switch
        {
            "us-ssn" => l["United States Social Security number (123-45-6789)"],
            "uk-nino" => l["United Kingdom National Insurance number (QQ 12 34 56 C)"],
            "es-dni" => l["Spain DNI and NIE (12345678Z)"],
            "nl-bsn" => l["Netherlands BSN (nine digits, 11-test)"],
            "ca-sin" => l["Canada Social Insurance number (nine digits, Luhn check)"],
            "au-tfn" => l["Australia Tax File number (nine digits)"],
            _ => format.Description,
        };
    }
}
