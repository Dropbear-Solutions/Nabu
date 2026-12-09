using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// Where converted paragraphs go: how far they are indented (in twips) and their paragraph style, if any. In a box
/// (<see cref="Boxed"/>, a callout drawn by its paragraphs' borders) every paragraph keeps the same indent, or Word
/// would break the box apart: lists are written with their bullets and numbers as text, and quotes are not indented.
/// </summary>
internal readonly record struct WordBlock(int Indent = 0, string? Style = null, bool Boxed = false);

/// <summary>
/// EXP-04 (ADR 0061): turns the sanitised rich text of a guide (SEC-14: paragraphs, line breaks, bold, italic,
/// underline, strike-through, links, lists, code and quotes) into Word paragraphs. Whitespace collapses as a browser
/// collapses it, except in code blocks. Links become hyperlinks only to http, https and mailto addresses; any other
/// keeps its words. Lists use Word's own numbering, nested up to nine levels; each numbered list starts at 1.
/// </summary>
internal sealed class HtmlToWord(MainDocumentPart main, WordNumbering numbering)
{
    /// <summary>The indent of each level of a list, in twips (a quarter of an inch).</summary>
    public const int ListIndent = 360;

    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "pre", "blockquote", "ul", "ol", "li", "h1", "h2", "h3", "h4", "h5", "h6", "table", "tr", "hr",
    };

    /// <summary>The paragraphs of <paramref name="html"/>; none for empty HTML.</summary>
    public List<Paragraph> Convert(string? html, WordBlock block)
    {
        var output = new List<Paragraph>();
        if (string.IsNullOrWhiteSpace(html))
        {
            return output;
        }

        using var document = new HtmlParser().ParseDocument("<!doctype html><html><body></body></html>");
        var body = document.Body!;
        body.InnerHtml = html;
        Blocks(body.ChildNodes, block, output);
        return output;
    }

    /// <summary>Paragraph properties for a block, with numbering and a hanging indent for list items.</summary>
    public static ParagraphProperties Properties(WordBlock block, int? numberingId = null, int level = 0, int hanging = 0)
    {
        var properties = new ParagraphProperties();
        if (block.Style is { } style)
        {
            properties.ParagraphStyleId = new ParagraphStyleId { Val = style };
        }

        if (numberingId is { } id)
        {
            properties.NumberingProperties = new NumberingProperties(new NumberingLevelReference { Val = level }, new NumberingId { Val = id });
        }

        if (block.Indent > 0 || hanging > 0)
        {
            var indentation = new Indentation { Left = (block.Indent + hanging).ToString(System.Globalization.CultureInfo.InvariantCulture) };
            if (hanging > 0)
            {
                indentation.Hanging = hanging.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            properties.Indentation = indentation;
        }

        return properties;
    }

    private void Blocks(INodeList nodes, WordBlock block, List<Paragraph> output)
    {
        var inline = new InlineContent();
        foreach (var node in nodes)
        {
            if (node is IElement element && BlockElements.Contains(element.LocalName))
            {
                Flush(inline, Properties(block), output);
                inline = new InlineContent();
                Block(element, block, output);
            }
            else
            {
                Inline(node, inline, default);
            }
        }

        Flush(inline, Properties(block), output);
    }

    private void Block(IElement element, WordBlock block, List<Paragraph> output)
    {
        switch (element.LocalName)
        {
            case "pre":
                output.Add(CodeBlock(element.TextContent, block));
                break;
            case "hr":
            {
                // ADR 0074: a page's divider, as an empty paragraph ruled underneath.
                var rule = Properties(block);
                rule.ParagraphBorders = new ParagraphBorders(new BottomBorder { Val = BorderValues.Single, Size = 6, Space = 1, Color = "ADB5BD" });
                output.Add(new Paragraph(rule));
                break;
            }

            case "blockquote" when block.Boxed:
                Blocks(element.ChildNodes, block, output);
                break;
            case "blockquote":
                Blocks(element.ChildNodes, block with { Indent = block.Indent + ListIndent, Style = block.Style ?? WordStyles.Quote }, output);
                break;
            case "ul" or "ol" when block.Boxed:
                TextList(element, block, 0, output);
                break;
            case "ul" or "ol":
                List(element, block, 0, output);
                break;
            default:
                // Paragraphs, and anything block-like the sanitiser would not have kept, as their content.
                Blocks(element.ChildNodes, block, output);
                break;
        }
    }

    /// <summary>A list's items, each a numbered paragraph, with nested lists one level deeper.</summary>
    private void List(IElement list, WordBlock block, int depth, List<Paragraph> output)
    {
        var level = Math.Min(depth, WordNumbering.MaxLevel);
        var id = list.LocalName == "ol" ? numbering.NewOrderedList(level) : WordNumbering.BulletsId;
        var itemBlock = block with { Indent = block.Indent + (ListIndent * level) };
        var textBlock = block with { Indent = block.Indent + (ListIndent * (level + 1)) };
        foreach (var item in list.Children)
        {
            if (!item.LocalName.Equals("li", StringComparison.OrdinalIgnoreCase))
            {
                Block(item, textBlock, output);
                continue;
            }

            // The item's first paragraph carries its bullet or number; what follows a nested list is indented under it.
            var numbered = true;
            var inline = new InlineContent();
            foreach (var node in item.ChildNodes)
            {
                if (node is IElement element && BlockElements.Contains(element.LocalName))
                {
                    numbered = FlushItem(inline, itemBlock, textBlock, id, level, numbered, output);
                    inline = new InlineContent();
                    if (element.LocalName is "ul" or "ol")
                    {
                        List(element, block, depth + 1, output);
                    }
                    else if (element.LocalName is "p" or "div" && numbered)
                    {
                        // <li><p>text</p></li>: the paragraph is the item's own text.
                        foreach (var child in element.ChildNodes)
                        {
                            Inline(child, inline, default);
                        }

                        numbered = FlushItem(inline, itemBlock, textBlock, id, level, numbered, output);
                        inline = new InlineContent();
                    }
                    else
                    {
                        Block(element, textBlock, output);
                    }
                }
                else
                {
                    Inline(node, inline, default);
                }
            }

            FlushItem(inline, itemBlock, textBlock, id, level, numbered, output);
        }
    }

    /// <summary>A list in a box: each item a paragraph of the box that starts with its bullet or number, as text.</summary>
    private void TextList(IElement list, WordBlock block, int depth, List<Paragraph> output)
    {
        var number = 0;
        foreach (var item in list.Children)
        {
            if (!item.LocalName.Equals("li", StringComparison.OrdinalIgnoreCase))
            {
                Block(item, block, output);
                continue;
            }

            number++;
            var marker = list.LocalName == "ol"
                ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) + "."
                : WordNumbering.Bullets[depth % WordNumbering.Bullets.Length];
            var inline = new InlineContent();
            inline.AddLiteral(new string('\u00A0', 4 * Math.Min(depth, WordNumbering.MaxLevel)) + marker + "\u00A0");
            foreach (var node in item.ChildNodes)
            {
                if (node is IElement element && element.LocalName is "ul" or "ol")
                {
                    Flush(inline, Properties(block), output);
                    inline = new InlineContent();
                    TextList(element, block, depth + 1, output);
                }
                else if (node is IElement other && BlockElements.Contains(other.LocalName) && other.LocalName is not ("p" or "div"))
                {
                    Flush(inline, Properties(block), output);
                    inline = new InlineContent();
                    Block(other, block, output);
                }
                else
                {
                    Inline(node, inline, default);
                }
            }

            Flush(inline, Properties(block), output);
        }
    }

    /// <summary>Writes the item's paragraph, numbered if it is its first; returns whether the next one still is.</summary>
    private static bool FlushItem(InlineContent inline, WordBlock itemBlock, WordBlock textBlock, int id, int level, bool numbered, List<Paragraph> output)
    {
        if (!inline.HasContent)
        {
            return numbered;
        }

        var properties = numbered ? Properties(itemBlock, id, level, ListIndent) : Properties(textBlock);
        Flush(inline, properties, output);
        return false;
    }

    private static Paragraph CodeBlock(string text, WordBlock block)
    {
        // In a callout or quote, the paragraph keeps the box's style and the code its own font.
        var own = block.Style is null;
        var paragraph = new Paragraph(Properties(own ? block with { Style = WordStyles.CodeBlock } : block));
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                paragraph.Append(new Run(new Break()));
            }

            var parts = WordText.Clean(lines[i]).Split('\t');
            for (var j = 0; j < parts.Length; j++)
            {
                if (j > 0)
                {
                    paragraph.Append(new Run(new TabChar()));
                }

                if (parts[j].Length > 0)
                {
                    var run = new Run(new Text(parts[j]) { Space = SpaceProcessingModeValues.Preserve });
                    if (!own)
                    {
                        run.RunProperties = new RunProperties { RunStyle = new RunStyle { Val = WordStyles.Code } };
                    }

                    paragraph.Append(run);
                }
            }
        }

        return paragraph;
    }

    private void Inline(INode node, InlineContent output, Formatting format)
    {
        switch (node)
        {
            case IText text:
                output.AddText(text.Data, format);
                break;
            case IElement element:
                switch (element.LocalName)
                {
                    case "br":
                        output.AddBreak();
                        break;
                    case "p" or "div":
                        // Only inside a list item in a box: its paragraph is the item's own text.
                        Children(element, output, format);
                        break;
                    case "strong" or "b":
                        Children(element, output, format with { Bold = true });
                        break;
                    case "em" or "i":
                        Children(element, output, format with { Italic = true });
                        break;
                    case "u":
                        Children(element, output, format with { Underline = true });
                        break;
                    case "s" or "del" or "strike":
                        Children(element, output, format with { Strike = true });
                        break;
                    case "code":
                        output.AddText(element.TextContent, format with { Code = true });
                        break;
                    case "a":
                        Link(element, output, format);
                        break;
                    default:
                        Children(element, output, format);
                        break;
                }

                break;
        }
    }

    private void Children(IElement element, InlineContent output, Formatting format)
    {
        foreach (var child in element.ChildNodes)
        {
            Inline(child, output, format);
        }
    }

    private void Link(IElement anchor, InlineContent output, Formatting format)
    {
        var href = anchor.GetAttribute("href")?.Trim();
        if (string.IsNullOrEmpty(href) || !Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto"))
        {
            Children(anchor, output, format);
            return;
        }

        var hyperlink = new Hyperlink { Id = main.AddHyperlinkRelationship(uri, isExternal: true).Id, History = OnOffValue.FromBoolean(true) };
        output.Open(hyperlink);
        Children(anchor, output, format with { Link = true });
        if (!output.Close(hyperlink))
        {
            // A link with no words reads as its address.
            output.Open(hyperlink);
            output.AddText(href, format with { Link = true });
            output.Close(hyperlink);
        }
    }

    private static void Flush(InlineContent inline, ParagraphProperties properties, List<Paragraph> output)
    {
        if (inline.Finish() is { } content)
        {
            var paragraph = new Paragraph(properties);
            paragraph.Append(content);
            output.Add(paragraph);
        }
    }

    /// <summary>How a run of text looks.</summary>
    private readonly record struct Formatting(bool Bold, bool Italic, bool Underline, bool Strike, bool Code, bool Link)
    {
        public RunProperties? Properties()
        {
            if (!Bold && !Italic && !Underline && !Strike && !Code && !Link)
            {
                return null;
            }

            var properties = new RunProperties();
            if (Link || Code)
            {
                properties.RunStyle = new RunStyle { Val = Link ? WordStyles.Hyperlink : WordStyles.Code };
            }

            if (Bold)
            {
                properties.Bold = new Bold();
            }

            if (Italic)
            {
                properties.Italic = new Italic();
            }

            if (Strike)
            {
                properties.Strike = new Strike();
            }

            if (Underline)
            {
                properties.Underline = new Underline { Val = UnderlineValues.Single };
            }

            return properties;
        }
    }

    /// <summary>
    /// The runs of one paragraph as they are read, with whitespace collapsed as HTML collapses it: runs of spaces and
    /// line ends become one space, and none starts or ends the paragraph or follows a line break. A line break that
    /// ends the paragraph is dropped, but a paragraph that was only a line break stays, as an empty line.
    /// </summary>
    private sealed class InlineContent
    {
        private readonly List<OpenXmlElement> _items = [];
        private Hyperlink? _link;
        private bool _afterSpace = true;
        private bool _hadBreak;

        public bool HasContent => _items.Count > 0 || _hadBreak;

        public void AddText(string text, Formatting format)
        {
            var collapsed = new StringBuilder(text.Length);
            foreach (var c in WordText.Clean(text))
            {
                if (char.IsWhiteSpace(c))
                {
                    if (!_afterSpace)
                    {
                        collapsed.Append(' ');
                        _afterSpace = true;
                    }
                }
                else
                {
                    collapsed.Append(c);
                    _afterSpace = false;
                }
            }

            if (collapsed.Length > 0)
            {
                var run = new Run(new Text(collapsed.ToString()) { Space = SpaceProcessingModeValues.Preserve });
                if (format.Properties() is { } properties)
                {
                    run.RunProperties = properties;
                }

                Add(run);
            }
        }

        /// <summary>Text written exactly as it is, such as a list item's bullet; what follows starts without a space.</summary>
        public void AddLiteral(string text)
        {
            Add(new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
            _afterSpace = true;
        }

        public void AddBreak()
        {
            Add(new Run(new Break()));
            _afterSpace = true;
            _hadBreak = true;
        }

        public void Open(Hyperlink link) => _link = link;

        /// <summary>Ends a link; false (and nothing added) when it had no words.</summary>
        public bool Close(Hyperlink link)
        {
            _link = null;
            if (!link.HasChildren)
            {
                return false;
            }

            _items.Add(link);
            return true;
        }

        /// <summary>The paragraph's runs, or null when it has nothing to show.</summary>
        public List<OpenXmlElement>? Finish()
        {
            // A trailing space and a trailing line break are not shown by a browser either.
            TrimEnd();
            if (_items.Count > 0 && _items[^1] is Run last && last.ChildElements.Count == 1 && last.GetFirstChild<Break>() is not null)
            {
                _items.RemoveAt(_items.Count - 1);
                TrimEnd();
            }

            return _items.Count > 0 || _hadBreak ? _items : null;
        }

        private void Add(Run run)
        {
            if (_link is not null)
            {
                _link.Append(run);
            }
            else
            {
                _items.Add(run);
            }
        }

        private void TrimEnd()
        {
            var runs = _items.SelectMany(i => i is Run run ? [run] : i.Elements<Run>()).ToList();
            if (runs.Count == 0 || runs[^1].GetFirstChild<Text>() is not { } text || !text.Text.EndsWith(' '))
            {
                return;
            }

            text.Text = text.Text.TrimEnd(' ');
            if (text.Text.Length == 0)
            {
                // The run held only the space: it goes, and so does a link left with no words.
                var parent = runs[^1].Parent;
                if (parent is Hyperlink link)
                {
                    runs[^1].Remove();
                    if (!link.HasChildren)
                    {
                        _items.Remove(link);
                    }
                }
                else
                {
                    _items.Remove(runs[^1]);
                }
            }
        }
    }
}

/// <summary>Text for Word: without the characters XML 1.0 cannot hold (control characters, lone surrogates).</summary>
internal static class WordText
{
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        StringBuilder? builder = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var valid = c is '\t' or '\n' or '\r' || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD);
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                builder?.Append(c).Append(text[i + 1]);
                i++;
                continue;
            }

            if (valid)
            {
                builder?.Append(c);
            }
            else
            {
                builder ??= new StringBuilder(text, 0, i, text.Length);
            }
        }

        return builder?.ToString() ?? text;
    }
}
