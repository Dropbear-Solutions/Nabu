using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Nabu.Core.Guides;

namespace Nabu.Core.Imports;

/// <summary>EXP-10: what an imported step's text says was done, and the address it went to, for a "Navigate to" step.</summary>
public sealed record ImportedAction(StepActionType ActionType, string? PageUrl);

/// <summary>EXP-10: imported text as the HTML Nabu stores (before it is sanitised), and what a step's text says was done.</summary>
public static partial class ImportedText
{
    /// <summary>
    /// The paragraphs as HTML paragraphs: text encoded, links kept (http and https only), and addresses written out in
    /// the text made into links, as Scribe shows them.
    /// </summary>
    public static string ToHtml(IEnumerable<ImportedParagraph> paragraphs)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        var html = new StringBuilder();
        foreach (var paragraph in paragraphs.Where(p => !p.IsEmpty))
        {
            html.Append("<p>");
            foreach (var run in paragraph.Runs)
            {
                if (WebAddress(run.Href) is { } href)
                {
                    html.Append("<a href=\"").Append(WebUtility.HtmlEncode(href)).Append("\">").Append(WebUtility.HtmlEncode(run.Text)).Append("</a>");
                }
                else
                {
                    AppendLinked(html, run.Text);
                }
            }

            html.Append("</p>");
        }

        return html.ToString();
    }

    /// <summary>The paragraph as HTML (see <see cref="ToHtml(IEnumerable{ImportedParagraph})"/>).</summary>
    public static string ToHtml(ImportedParagraph paragraph) => ToHtml([paragraph]);

    /// <summary>
    /// What a step's text says was done, from the English verbs Scribe writes ("Click", "Type", "Navigate to"):
    /// <see cref="StepActionType.Manual"/> for anything else. A "Navigate to" step's address is its page.
    /// </summary>
    public static ImportedAction ActionOf(ImportedParagraph text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var plain = ImportedGuide.Clean(text.Text);
        var verb = VerbPattern().Match(plain);
        var action = !verb.Success ? StepActionType.Manual : verb.Groups[1].Value.ToUpperInvariant() switch
        {
            "CLICK" or "DOUBLE-CLICK" or "DOUBLE CLICK" or "RIGHT-CLICK" or "RIGHT CLICK" or "TAP" => StepActionType.Click,
            "TYPE" or "ENTER" or "PASTE" => StepActionType.Type,
            "NAVIGATE TO" or "GO TO" or "OPEN" or "VISIT" => StepActionType.Navigate,
            "SELECT" or "CHOOSE" or "CHECK" or "UNCHECK" => StepActionType.Select,
            "PRESS" => StepActionType.KeyPress,
            _ => StepActionType.Manual,
        };

        if (action != StepActionType.Navigate)
        {
            return new ImportedAction(action, null);
        }

        // The address the step links to, or the first one written in it; "Open the Reports menu" is not navigating.
        var url = text.Runs.Select(r => WebAddress(r.Href)).FirstOrDefault(h => h is not null)
            ?? AddressPattern().Matches(plain).Select(m => WebAddress(Trimmed(m.Value))).FirstOrDefault(h => h is not null);
        return url is { Length: <= Step.PageUrlMaxLength }
            ? new ImportedAction(StepActionType.Navigate, url)
            : new ImportedAction(verb.Groups[1].Value.Equals("open", StringComparison.OrdinalIgnoreCase) ? StepActionType.Manual : StepActionType.Navigate, null);
    }

    /// <summary>The host of the first page a guide's steps went to, for the guide's site (LIB-05); null without one.</summary>
    public static string? SourceDomainOf(IEnumerable<string?> pageUrls)
    {
        ArgumentNullException.ThrowIfNull(pageUrls);
        return pageUrls.Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : null)
            .FirstOrDefault(h => h is { Length: > 0 and <= Guide.SourceDomainMaxLength });
    }

    /// <summary>An absolute http or https address as written, or null for anything else (javascript:, file:, relative).</summary>
    public static string? WebAddress(string? href)
    {
        var value = href?.Trim();
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrEmpty(uri.Host)
            ? value
            : null;
    }

    private static void AppendLinked(StringBuilder html, string text)
    {
        var at = 0;
        foreach (Match match in AddressPattern().Matches(text))
        {
            var address = Trimmed(match.Value);
            if (WebAddress(address) is not { } href)
            {
                continue;
            }

            html.Append(WebUtility.HtmlEncode(text[at..match.Index]))
                .Append("<a href=\"").Append(WebUtility.HtmlEncode(href)).Append("\">").Append(WebUtility.HtmlEncode(address)).Append("</a>");
            at = match.Index + address.Length;
        }

        html.Append(WebUtility.HtmlEncode(text[at..]));
    }

    /// <summary>An address without the punctuation that ends the sentence it is in ("Go to https://example.com.").</summary>
    private static string Trimmed(string address) => address.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '"', '\'', '”', '’');

    [GeneratedRegex(@"^(double[- ]click|right[- ]click|click|tap|type|enter|paste|navigate to|go to|open|visit|select|choose|check|uncheck|press)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VerbPattern();

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AddressPattern();
}
