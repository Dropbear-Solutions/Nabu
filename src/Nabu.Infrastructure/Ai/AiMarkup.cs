using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Nabu.Infrastructure.Ai;

/// <summary>
/// AI-02 to AI-06 (ADR 0062): the AI writes plain text with names in <c>**double asterisks**</c>, paragraphs split by
/// blank lines and list items starting with <c>- </c>. This turns that into the HTML Nabu stores: everything else the AI
/// wrote is encoded, so an answer can never add markup, links or scripts. Callers still sanitise the result.
/// </summary>
public static partial class AiMarkup
{
    /// <summary>HTML for a step, a callout or a description.</summary>
    public static string ToHtml(string? text)
    {
        var html = new StringBuilder();
        foreach (var block in Blocks(text))
        {
            if (block.All(IsListItem))
            {
                html.Append("<ul>");
                foreach (var line in block)
                {
                    html.Append("<li>").Append(Inline(line.TrimStart()[2..])).Append("</li>");
                }

                html.Append("</ul>");
            }
            else
            {
                html.Append("<p>").Append(string.Join("<br>", block.Select(Inline))).Append("</p>");
            }
        }

        return html.ToString();
    }

    /// <summary>Text on one line without the asterisks, for a title or a page heading.</summary>
    public static string ToPlain(string? text) =>
        Whitespace().Replace(Bold().Replace(text ?? string.Empty, "$1"), " ").Trim();

    /// <summary>L10N-03: the guide's language as the prompt names it, such as "German (Germany)"; English when unknown.</summary>
    public static string LanguageName(string? code)
    {
        try
        {
            return string.IsNullOrWhiteSpace(code) ? "English" : CultureInfo.GetCultureInfo(code, predefinedOnly: true).EnglishName;
        }
        catch (CultureNotFoundException)
        {
            return "English";
        }
    }

    private static List<List<string>> Blocks(string? text)
    {
        List<List<string>> blocks = [];
        List<string> current = [];
        foreach (var raw in (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                if (current.Count > 0)
                {
                    blocks.Add(current);
                    current = [];
                }

                continue;
            }

            // A list that follows a line of text on the next line starts a block of its own.
            if (current.Count > 0 && IsListItem(line) != IsListItem(current[^1]))
            {
                blocks.Add(current);
                current = [];
            }

            current.Add(line);
        }

        if (current.Count > 0)
        {
            blocks.Add(current);
        }

        return blocks;
    }

    private static bool IsListItem(string line) => line.TrimStart().StartsWith("- ", StringComparison.Ordinal) || line.TrimStart().StartsWith("* ", StringComparison.Ordinal);

    private static string Inline(string text)
    {
        var html = new StringBuilder();
        var last = 0;
        foreach (Match match in Bold().Matches(text))
        {
            html.Append(WebUtility.HtmlEncode(text[last..match.Index]))
                .Append("<strong>").Append(WebUtility.HtmlEncode(match.Groups[1].Value)).Append("</strong>");
            last = match.Index + match.Length;
        }

        return html.Append(WebUtility.HtmlEncode(text[last..])).ToString();
    }

    [GeneratedRegex(@"\*\*(.+?)\*\*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Bold();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Whitespace();
}
