using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// EXP-02: turns the sanitised rich text of a guide (SEC-14: paragraphs, line breaks, bold, italic, underline,
/// strike-through, links, lists, code and quotes) into CommonMark with the GitHub strike-through extension. Text is
/// escaped, so nothing a person typed becomes Markdown syntax or raw HTML in the file. Underline has no Markdown
/// form and is dropped; the words stay.
/// </summary>
public static partial class HtmlToMarkdown
{
    private const string HardBreak = "\\\n";

    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "pre", "blockquote", "ul", "ol", "li", "h1", "h2", "h3", "h4", "h5", "h6", "table", "tr", "hr",
    };

    /// <summary>Converts sanitised HTML to Markdown blocks separated by blank lines; empty for empty HTML.</summary>
    public static string Convert(string? html) => Convert(html, prepare: null);

    /// <summary>
    /// EDT-07 (ADR 0077): converts a step's sanitised text, whose callouts become quotes that start with their label in
    /// bold (<c>&gt; **Warning:** …</c>), as callouts between steps do.
    /// </summary>
    public static string Convert(string? html, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        return Convert(html, (document, body) => QuoteCallouts(document, body, l));
    }

    private static string Convert(string? html, Action<IDocument, IElement>? prepare)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        using var document = new HtmlParser().ParseDocument("<!doctype html><html><body></body></html>");
        var body = document.Body!;
        body.InnerHtml = html;
        prepare?.Invoke(document, body);
        var blocks = new List<string>();
        RenderBlocks(body.ChildNodes, blocks);
        return string.Join("\n\n", blocks);
    }

    /// <summary>
    /// Escapes text so it reads literally in Markdown: every character that could start emphasis, code, a link, raw
    /// HTML, an entity, a table cell or strike-through gets a backslash. Use <see cref="EscapeLineStarts"/> as well
    /// when the text starts a line.
    /// </summary>
    public static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var escape = c switch
            {
                '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '|' or '~' => true,

                // Only an ampersand that could start an entity (&amp; &#169;) needs it.
                '&' => i + 1 < text.Length && (char.IsAsciiLetterOrDigit(text[i + 1]) || text[i + 1] == '#'),
                _ => false,
            };
            if (escape)
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>Escapes what would make a line a heading, quote, list item or rule (<c># x</c>, <c>&gt; x</c>, <c>- x</c>, <c>1. x</c>, <c>===</c>).</summary>
    public static string EscapeLineStarts(string block)
    {
        ArgumentNullException.ThrowIfNull(block);
        var lines = block.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] is '-' or '+' or '=' or '#' or '>')
            {
                lines[i] = "\\" + line;
            }
            else if (OrderedListStart().Match(line) is { Success: true } match)
            {
                lines[i] = line.Insert(match.Length - 1, "\\");
            }
        }

        return string.Join('\n', lines);
    }

    private static void QuoteCallouts(IDocument document, IElement body, IStringLocalizer l)
    {
        foreach (var callout in body.Children.Where(Callouts.IsCallout).ToList())
        {
            var label = document.CreateElement("strong");
            label.TextContent = Callouts.Label(Callouts.StyleOf(callout), l) + ":";
            if (callout.FirstElementChild is { LocalName: "p" } first)
            {
                first.Prepend(label, document.CreateTextNode(" "));
            }
            else
            {
                var paragraph = document.CreateElement("p");
                paragraph.Append(label);
                callout.Prepend(paragraph);
            }

            var quote = document.CreateElement("blockquote");
            quote.Append([.. callout.ChildNodes]);
            callout.Replace(quote);
        }
    }

    private static void RenderBlocks(INodeList nodes, List<string> blocks)
    {
        var inline = new StringBuilder();
        foreach (var node in nodes)
        {
            if (node is IElement element && BlockElements.Contains(element.LocalName))
            {
                Flush(inline, blocks);
                RenderBlock(element, blocks);
            }
            else
            {
                RenderInline(node, inline);
            }
        }

        Flush(inline, blocks);
    }

    private static void Flush(StringBuilder inline, List<string> blocks)
    {
        var paragraph = FinishParagraph(inline.ToString());
        if (paragraph.Length > 0)
        {
            blocks.Add(paragraph);
        }

        inline.Clear();
    }

    private static void RenderBlock(IElement element, List<string> blocks)
    {
        switch (element.LocalName)
        {
            case "pre":
                var code = element.TextContent.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
                if (code.Length > 0)
                {
                    var fence = new string('`', Math.Max(3, LongestRun(code, '`') + 1));
                    blocks.Add($"{fence}\n{code}\n{fence}");
                }

                break;
            case "blockquote":
                var quoted = new List<string>();
                RenderBlocks(element.ChildNodes, quoted);
                if (quoted.Count > 0)
                {
                    blocks.Add(string.Join('\n', string.Join("\n\n", quoted).Split('\n').Select(l => l.Length == 0 ? ">" : "> " + l)));
                }

                break;
            case "hr":
                // ADR 0074: a page's divider.
                blocks.Add("---");
                break;
            case "ul" or "ol":
                var list = RenderList(element);
                if (list.Length > 0)
                {
                    blocks.Add(list);
                }

                break;
            default:
                // Paragraphs, and anything block-like the sanitiser would not have kept, as their content.
                RenderBlocks(element.ChildNodes, blocks);
                break;
        }
    }

    private static string RenderList(IElement list)
    {
        var ordered = list.LocalName == "ol";
        var lines = new List<string>();
        var number = 1;
        foreach (var item in list.Children)
        {
            var marker = ordered ? $"{number}. " : "- ";
            var content = new List<string>();
            if (item.LocalName == "li")
            {
                RenderBlocks(item.ChildNodes, content);
            }
            else
            {
                RenderBlock(item, content);
            }

            // A nested list follows its item's text directly, so the list stays tight.
            var text = string.Concat(content.Select((block, i) => i == 0 ? block : (ListStart().IsMatch(block) ? "\n" : "\n\n") + block));
            if (text.Length == 0)
            {
                continue;
            }

            var indent = new string(' ', marker.Length);
            var itemLines = text.Split('\n');
            lines.Add(marker + itemLines[0]);
            lines.AddRange(itemLines.Skip(1).Select(l => l.Length == 0 ? l : indent + l));
            number++;
        }

        return string.Join('\n', lines);
    }

    private static void RenderInline(INode node, StringBuilder output)
    {
        switch (node)
        {
            case IText text:
                output.Append(Escape(CollapseWhitespace().Replace(text.Data, " ")));
                break;
            case IElement element:
                switch (element.LocalName)
                {
                    case "br":
                        output.Append(HardBreak);
                        break;
                    case "strong" or "b":
                        Wrap(element, output, "**");
                        break;
                    case "em" or "i":
                        Wrap(element, output, "*");
                        break;
                    case "s" or "del" or "strike":
                        Wrap(element, output, "~~");
                        break;
                    case "code":
                        output.Append(CodeSpan(element.TextContent));
                        break;
                    case "a":
                        output.Append(Link(element));
                        break;
                    default:
                        RenderChildren(element, output);
                        break;
                }

                break;
        }
    }

    private static void RenderChildren(IElement element, StringBuilder output)
    {
        foreach (var child in element.ChildNodes)
        {
            RenderInline(child, output);
        }
    }

    /// <summary>Emphasis markers must touch the words they wrap, so surrounding spaces move outside them.</summary>
    private static void Wrap(IElement element, StringBuilder output, string marker)
    {
        var inner = new StringBuilder();
        RenderChildren(element, inner);
        var text = inner.ToString();
        var core = text.Trim(' ');
        if (core.Length == 0 || core.Contains(HardBreak, StringComparison.Ordinal))
        {
            output.Append(text);
            return;
        }

        var lead = text[..(text.Length - text.TrimStart(' ').Length)];
        var trail = text[text.TrimEnd(' ').Length..];
        output.Append(lead).Append(marker).Append(core).Append(marker).Append(trail);
    }

    private static string CodeSpan(string text)
    {
        var code = CollapseWhitespace().Replace(text, " ");
        if (code.Trim().Length == 0)
        {
            return Escape(code);
        }

        var fence = new string('`', LongestRun(code, '`') + 1);
        var pad = code.StartsWith('`') || code.EndsWith('`') || (code.StartsWith(' ') && code.EndsWith(' ')) ? " " : string.Empty;
        return fence + pad + code + pad + fence;
    }

    private static string Link(IElement anchor)
    {
        var inner = new StringBuilder();
        RenderChildren(anchor, inner);
        var text = inner.ToString().Trim();
        var href = anchor.GetAttribute("href")?.Trim();
        if (string.IsNullOrEmpty(href) || !Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto"))
        {
            return text;
        }

        var destination = EscapeUrl(href);
        return $"[{(text.Length == 0 ? Escape(href) : text)}]({destination})";
    }

    /// <summary>A link destination with nothing in it that would end it early or be read as markup.</summary>
    private static string EscapeUrl(string url)
    {
        var builder = new StringBuilder(url.Length);
        foreach (var c in url)
        {
            builder.Append(c switch
            {
                ' ' => "%20",
                '(' => "%28",
                ')' => "%29",
                '<' => "%3C",
                '>' => "%3E",
                '\\' => "%5C",
                _ when char.IsControl(c) => string.Empty,
                _ => c.ToString(),
            });
        }

        return builder.ToString();
    }

    /// <summary>A paragraph with HTML's whitespace rules applied: lines trimmed, blank lines dropped.</summary>
    private static string FinishParagraph(string text)
    {
        var lines = text.Split('\n')
            .Select(l => MultipleSpaces().Replace(l, " ").Trim(' '))
            .ToList();

        // A hard break with nothing after it would leave a stray backslash.
        while (lines.Count > 0 && (lines[^1].Length == 0 || lines[^1] == "\\"))
        {
            lines.RemoveAt(lines.Count - 1);
            if (lines.Count > 0 && lines[^1].EndsWith('\\'))
            {
                lines[^1] = lines[^1][..^1].TrimEnd(' ');
            }
        }

        while (lines.Count > 0 && lines[0].Length == 0)
        {
            lines.RemoveAt(0);
        }

        return EscapeLineStarts(string.Join('\n', lines.Where(l => l.Length > 0)));
    }

    private static int LongestRun(string text, char c)
    {
        int longest = 0, current = 0;
        foreach (var ch in text)
        {
            current = ch == c ? current + 1 : 0;
            longest = Math.Max(longest, current);
        }

        return longest;
    }

    [GeneratedRegex(@"[ \t\r\n\f]+", RegexOptions.CultureInvariant)]
    private static partial Regex CollapseWhitespace();

    [GeneratedRegex(" {2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultipleSpaces();

    [GeneratedRegex(@"^\d{1,9}[.)]", RegexOptions.CultureInvariant)]
    private static partial Regex OrderedListStart();

    [GeneratedRegex(@"^(- |\d{1,9}\. )", RegexOptions.CultureInvariant)]
    private static partial Regex ListStart();
}
