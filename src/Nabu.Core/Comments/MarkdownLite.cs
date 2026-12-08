using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Nabu.Core.Comments;

/// <summary>
/// COL-01 and COL-02 (ADR 0040): the Markdown-lite of comments, rendered on the server. Supported: paragraphs (a blank
/// line) and line breaks, bulleted (<c>- </c>, <c>* </c>) and numbered (<c>1. </c>) lists, <c>**bold**</c>,
/// <c>*italic*</c> or <c>_italic_</c>, <c>`code`</c>, links <c>[text](https://…)</c> (http, https and mailto only),
/// bare http and https addresses, and mentions <c>@[Name](user:{id})</c>. Everything else is text: every character
/// of the source is HTML-encoded, so the output contains only the elements this class writes (and is sanitised again
/// by the caller). A mention shows the person's current name, or the one written when they are unknown.
/// </summary>
public static partial class MarkdownLite
{
    /// <summary>The deepest bold-in-italic-in-bold nesting rendered; deeper markers stay as text.</summary>
    private const int MaxDepth = 4;

    /// <summary>The people a comment mentions, in order, each once.</summary>
    public static IReadOnlyList<Guid> MentionedUserIds(string? source)
    {
        var ids = new List<Guid>();
        if (string.IsNullOrEmpty(source))
        {
            return ids;
        }

        try
        {
            foreach (Match match in MentionPattern().Matches(source))
            {
                if (Guid.TryParse(match.Groups["id"].Value, out var id) && !ids.Contains(id))
                {
                    ids.Add(id);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Not a comment anyone typed; it mentions nobody.
        }

        return ids;
    }

    /// <summary>The mention token for <paramref name="userId"/>, as the comment box inserts it.</summary>
    public static string Mention(Guid userId, string name) =>
        string.Create(CultureInfo.InvariantCulture, $"@[{CleanMentionName(name)}](user:{userId:D})");

    /// <summary>
    /// ADM-09 (ADR 0044): <paramref name="source"/> with every mention of <paramref name="userId"/> turned into the plain
    /// text <paramref name="replacement"/> (an erased person's name must not stay in other people's comments).
    /// </summary>
    public static string Unmention(string source, Guid userId, string replacement)
    {
        ArgumentNullException.ThrowIfNull(source);
        return MentionPattern().Replace(source, m => Guid.TryParse(m.Groups["id"].Value, out var id) && id == userId ? replacement : m.Value);
    }

    /// <summary>
    /// EXP-08 (ADR 0051): <paramref name="source"/> with every mention pointed at the person <paramref name="map"/> gives
    /// for its ID, or turned into the plain text <c>@Name</c> when it gives none (someone with no account here).
    /// </summary>
    public static string RemapMentions(string source, Func<Guid, Guid?> map)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(map);
        return MentionPattern().Replace(source, m =>
            Guid.TryParse(m.Groups["id"].Value, out var id) && map(id) is { } to
                ? Mention(to, m.Groups["name"].Value)
                : "@" + m.Groups["name"].Value);
    }

    /// <summary>Renders <paramref name="source"/> as HTML; <paramref name="nameOf"/> gives a mentioned person's current name.</summary>
    public static string ToHtml(string? source, Func<Guid, string?>? nameOf = null)
    {
        var html = new StringBuilder();
        foreach (var block in Blocks(source))
        {
            switch (block.Kind)
            {
                case BlockKind.Paragraph:
                    html.Append("<p>");
                    for (var i = 0; i < block.Lines.Count; i++)
                    {
                        if (i > 0)
                        {
                            html.Append("<br>");
                        }

                        Inline(html, block.Lines[i], nameOf, 0);
                    }

                    html.Append("</p>");
                    break;
                default:
                    var tag = block.Kind == BlockKind.Bullets ? "ul" : "ol";
                    html.Append('<').Append(tag).Append('>');
                    foreach (var item in block.Lines)
                    {
                        html.Append("<li>");
                        Inline(html, item, nameOf, 0);
                        html.Append("</li>");
                    }

                    html.Append("</").Append(tag).Append('>');
                    break;
            }
        }

        return html.ToString();
    }

    /// <summary>
    /// The text without its markup, for emails and previews: mentions as <c>@Name</c>, links as their text, at most
    /// <paramref name="maxLength"/> characters (cut at a word, with an ellipsis).
    /// </summary>
    public static string ToPlainText(string? source, Func<Guid, string?>? nameOf = null, int maxLength = int.MaxValue)
    {
        var text = new StringBuilder();
        foreach (var block in Blocks(source))
        {
            if (text.Length > 0)
            {
                text.Append('\n');
            }

            for (var i = 0; i < block.Lines.Count; i++)
            {
                if (i > 0)
                {
                    text.Append('\n');
                }

                if (block.Kind == BlockKind.Bullets)
                {
                    text.Append("• ");
                }
                else if (block.Kind == BlockKind.Numbers)
                {
                    text.Append(i + 1).Append(". ");
                }

                PlainInline(text, block.Lines[i], nameOf);
            }
        }

        var result = text.ToString().Trim();
        if (result.Length <= maxLength)
        {
            return result;
        }

        var cut = result.LastIndexOf(' ', Math.Max(0, maxLength - 1));
        return string.Concat(result.AsSpan(0, cut > maxLength / 2 ? cut : maxLength - 1).TrimEnd(), "…");
    }

    private static string CleanMentionName(string name) =>
        string.Join(' ', (name ?? string.Empty).Replace("[", "(", StringComparison.Ordinal).Replace("]", ")", StringComparison.Ordinal)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } clean ? clean[..Math.Min(clean.Length, 100)] : "?";

    /// <summary>A line's inline markup; text that takes too long to read (not anything typed) stays plain text.</summary>
    private static void Inline(StringBuilder html, string text, Func<Guid, string?>? nameOf, int depth)
    {
        var part = new StringBuilder();
        try
        {
            InlineCore(part, text, nameOf, depth);
        }
        catch (RegexMatchTimeoutException)
        {
            part.Clear().Append(Encode(text));
        }

        html.Append(part);
    }

    private static void InlineCore(StringBuilder html, string text, Func<Guid, string?>? nameOf, int depth)
    {
        var position = 0;
        foreach (Match match in InlinePattern().Matches(text))
        {
            html.Append(Encode(text[position..match.Index]));
            position = match.Index + match.Length;
            if (match.Groups["code"].Success)
            {
                html.Append("<code>").Append(Encode(match.Groups["code"].Value)).Append("</code>");
            }
            else if (match.Groups["mention"].Success)
            {
                var id = Guid.Parse(match.Groups["id"].Value);
                var name = nameOf?.Invoke(id) ?? match.Groups["name"].Value;
                html.Append("<span class=\"mention\" data-user-id=\"").Append(id.ToString("D")).Append("\">@").Append(Encode(name)).Append("</span>");
            }
            else if (match.Groups["link"].Success && depth < MaxDepth)
            {
                html.Append("<a href=\"").Append(Encode(match.Groups["href"].Value)).Append("\" rel=\"noopener noreferrer nofollow\" target=\"_blank\">");
                Inline(html, match.Groups["label"].Value, nameOf, depth + 1);
                html.Append("</a>");
            }
            else if (match.Groups["url"].Success)
            {
                var (url, trailing) = SplitTrailingPunctuation(match.Groups["url"].Value);
                html.Append("<a href=\"").Append(Encode(url)).Append("\" rel=\"noopener noreferrer nofollow\" target=\"_blank\">").Append(Encode(url)).Append("</a>").Append(Encode(trailing));
            }
            else if (match.Groups["bold"].Success && depth < MaxDepth)
            {
                html.Append("<strong>");
                Inline(html, match.Groups["bold"].Value, nameOf, depth + 1);
                html.Append("</strong>");
            }
            else if ((match.Groups["em1"].Success || match.Groups["em2"].Success) && depth < MaxDepth)
            {
                html.Append("<em>");
                Inline(html, match.Groups["em1"].Success ? match.Groups["em1"].Value : match.Groups["em2"].Value, nameOf, depth + 1);
                html.Append("</em>");
            }
            else
            {
                html.Append(Encode(match.Value));
            }
        }

        html.Append(Encode(text[position..]));
    }

    private static void PlainInline(StringBuilder text, string line, Func<Guid, string?>? nameOf)
    {
        var part = new StringBuilder();
        try
        {
            PlainInlineCore(part, line, nameOf);
        }
        catch (RegexMatchTimeoutException)
        {
            part.Clear().Append(line);
        }

        text.Append(part);
    }

    private static void PlainInlineCore(StringBuilder text, string line, Func<Guid, string?>? nameOf)
    {
        var position = 0;
        foreach (Match match in InlinePattern().Matches(line))
        {
            text.Append(line, position, match.Index - position);
            position = match.Index + match.Length;
            if (match.Groups["code"].Success)
            {
                text.Append(match.Groups["code"].Value);
            }
            else if (match.Groups["mention"].Success)
            {
                text.Append('@').Append(nameOf?.Invoke(Guid.Parse(match.Groups["id"].Value)) ?? match.Groups["name"].Value);
            }
            else if (match.Groups["link"].Success)
            {
                PlainInline(text, match.Groups["label"].Value, nameOf);
            }
            else if (match.Groups["bold"].Success)
            {
                PlainInline(text, match.Groups["bold"].Value, nameOf);
            }
            else if (match.Groups["em1"].Success || match.Groups["em2"].Success)
            {
                PlainInline(text, match.Groups["em1"].Success ? match.Groups["em1"].Value : match.Groups["em2"].Value, nameOf);
            }
            else
            {
                text.Append(match.Value);
            }
        }

        text.Append(line, position, line.Length - position);
    }

    /// <summary>A bare address does not take the full stop or bracket that ends the sentence around it.</summary>
    private static (string Url, string Trailing) SplitTrailingPunctuation(string url)
    {
        var end = url.Length;
        while (end > 0 && ".,;:!?'\"".Contains(url[end - 1], StringComparison.Ordinal))
        {
            end--;
        }

        return (url[..end], url[end..]);
    }

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    private static List<Block> Blocks(string? source)
    {
        var blocks = new List<Block>();
        if (string.IsNullOrWhiteSpace(source))
        {
            return blocks;
        }

        Block? current = null;
        foreach (var raw in source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0)
            {
                current = null;
                continue;
            }

            var trimmed = line.TrimStart();
            BlockKind kind;
            string content;
            if (trimmed.Length > 2 && trimmed[0] is '-' or '*' or '+' && trimmed[1] == ' ' && !trimmed.StartsWith("**", StringComparison.Ordinal))
            {
                kind = BlockKind.Bullets;
                content = trimmed[2..].TrimStart();
            }
            else if (NumberedItem().Match(trimmed) is { Success: true } numbered)
            {
                kind = BlockKind.Numbers;
                content = trimmed[numbered.Length..].TrimStart();
            }
            else
            {
                kind = BlockKind.Paragraph;
                content = line.Trim();
            }

            if (current is null || current.Kind != kind)
            {
                current = new Block(kind, []);
                blocks.Add(current);
            }

            current.Lines.Add(content);
        }

        return blocks;
    }

    private enum BlockKind
    {
        Paragraph,
        Bullets,
        Numbers,
    }

    private sealed record Block(BlockKind Kind, List<string> Lines);

    [GeneratedRegex(@"@\[(?<name>[^\]\n]{1,100})\]\(user:(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\)")]
    private static partial Regex MentionPattern();

    [GeneratedRegex(@"^\d{1,3}\.\s")]
    private static partial Regex NumberedItem();

    // One pass over a line: code first (nothing inside it is markup), then mentions, links, bare addresses, bold and
    // italic. Alternatives are tried left to right at each position; what matches nothing stays text.
    [GeneratedRegex(
        @"`(?<code>[^`\n]{1,500})`"
        + @"|(?<mention>@\[(?<name>[^\]\n]{1,100})\]\(user:(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\))"
        + @"|(?<link>\[(?<label>[^\]\n]{1,300})\]\((?<href>(?:https?://|mailto:)[^\s()<>""]{1,2000})\))"
        + @"|(?<url>\bhttps?://[^\s<>()""]{1,2000})"
        + @"|\*\*(?<bold>(?=\S)[^\n]{1,2000}?(?<=\S))\*\*"
        + @"|(?<![\w*])\*(?<em1>(?=[^\s*])[^\n*]{1,2000}?(?<=[^\s*]))\*(?![\w*])"
        + @"|(?<![\w_])_(?<em2>(?=[^\s_])[^\n_]{1,2000}?(?<=[^\s_]))_(?![\w_])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex InlinePattern();
}
