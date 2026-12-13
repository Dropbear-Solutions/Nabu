using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;

namespace Nabu.Infrastructure.Guides;

/// <summary>Sanitised rich text and its plain-text form.</summary>
public sealed record RichText(string Html, string Text)
{
    public static RichText Empty { get; } = new(string.Empty, string.Empty);
}

/// <summary>
/// SEC-14 and EDT-01: every piece of rich text is sanitised on the server with an allow-list before it is stored, so
/// stored HTML can be rendered as-is. Allowed: paragraphs, line breaks, bold, italic, underline, strike-through,
/// links (http, https and mailto, opened in a new tab without a referrer), lists, inline code, code blocks and
/// quotes. Everything else is dropped; the text inside unknown elements is kept, except for script-like elements,
/// which are removed with their content. A step's text may also hold callouts (<see cref="SanitizeStep"/>, EDT-07).
/// </summary>
public sealed class RichTextSanitizer
{
    private static readonly string[] AllowedTags = ["p", "br", "strong", "b", "em", "i", "u", "s", "a", "ul", "ol", "li", "code", "pre", "blockquote", "span"];

    private static readonly string[] RemovedWithContent =
        ["script", "style", "template", "noscript", "iframe", "object", "embed", "svg", "math", "head", "title", "textarea", "select", "button"];

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase) { "P", "DIV", "LI", "PRE", "BLOCKQUOTE", "UL", "OL", "H1", "H2", "H3", "H4", "H5", "H6", "TR" };

    // EDT-07 (ADR 0077): the blocks a callout inside a step may hold; anything else in it is wrapped in a paragraph.
    private static readonly HashSet<string> CalloutBlocks = new(StringComparer.OrdinalIgnoreCase) { "p", "ul", "ol", "pre", "blockquote" };

    private readonly HtmlSanitizer _sanitizer;
    private readonly HtmlSanitizer _stepSanitizer;

    public RichTextSanitizer()
    {
        _sanitizer = Create(AllowedTags, ["href"]);
        _stepSanitizer = Create([.. AllowedTags, "div"], ["href", Callouts.StyleAttribute]);
    }

    private static HtmlSanitizer Create(IEnumerable<string> tags, IEnumerable<string> attributes)
    {
        var sanitizer = new HtmlSanitizer(new HtmlSanitizerOptions
        {
            AllowedTags = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase),
            AllowedAttributes = new HashSet<string>(attributes, StringComparer.OrdinalIgnoreCase),
            AllowedSchemes = new HashSet<string>(["http", "https", "mailto"], StringComparer.OrdinalIgnoreCase),
            UriAttributes = new HashSet<string>(["href"], StringComparer.OrdinalIgnoreCase),
            AllowedCssProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            AllowedAtRules = new HashSet<AngleSharp.Css.Dom.CssRuleType>(),
            AllowedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        })
        {
            KeepChildNodes = true,
        };

        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is IHtmlAnchorElement anchor)
            {
                anchor.SetAttribute("rel", "noopener noreferrer nofollow");
                anchor.SetAttribute("target", "_blank");
            }
        };
        return sanitizer;
    }

    /// <summary>Sanitises <paramref name="html"/> and extracts its text.</summary>
    public RichText Sanitize(string? html) => Sanitize(html, _sanitizer, null);

    /// <summary>
    /// EDT-07 (ADR 0077): sanitises a step's text, which may also hold callouts: top-level
    /// <c>&lt;div class="nabu-callout" data-callout="tip|note|warning|danger"&gt;</c> elements of paragraphs (and
    /// lists, code blocks or quotes). Neighbouring callouts of one style become one (the editor writes each line of a
    /// callout as its own element), callouts without text are dropped, and any other <c>div</c> becomes a paragraph
    /// or, when it holds blocks or sits inside another element, gives way to what it holds.
    /// </summary>
    public RichText SanitizeStep(string? html) => Sanitize(html, _stepSanitizer, KeepCallouts);

    private static RichText Sanitize(string? html, HtmlSanitizer sanitizer, Action<IDocument, IElement>? after)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return RichText.Empty;
        }

        // A parser per call: this service is a singleton and AngleSharp's parser is not documented as thread-safe.
        // HtmlSanitizer's Sanitize methods are thread-safe while its options are not changed.
        using var document = new HtmlParser().ParseDocument("<!doctype html><html><body></body></html>");
        var body = document.Body!;
        body.InnerHtml = html;
        foreach (var element in body.QuerySelectorAll(string.Join(',', RemovedWithContent)).ToList())
        {
            element.Remove();
        }

        sanitizer.SanitizeDom(document, body);
        after?.Invoke(document, body);
        var text = ExtractText(body);
        return text.Length == 0 ? RichText.Empty : new RichText(body.InnerHtml.Trim(), text);
    }

    private static void KeepCallouts(IDocument document, IElement body)
    {
        foreach (var element in body.QuerySelectorAll("[" + Callouts.StyleAttribute + "]").Where(e => e.LocalName != "div").ToList())
        {
            element.RemoveAttribute(Callouts.StyleAttribute);
        }

        // Ancestors come first in document order, so a div that gives way can leave a callout at the top level.
        foreach (var div in body.QuerySelectorAll("div").ToList())
        {
            var topLevel = div.ParentElement == body;
            if (topLevel && Callouts.Parse(div.GetAttribute(Callouts.StyleAttribute)) is { } style)
            {
                foreach (var attribute in div.Attributes.Select(a => a.Name).ToList())
                {
                    div.RemoveAttribute(attribute);
                }

                div.ClassName = Callouts.ClassName;
                div.SetAttribute(Callouts.StyleAttribute, Callouts.Name(style));
            }
            else if ((topLevel || div.ParentElement is { LocalName: "div" }) && !div.Children.Any(c => BlockTags.Contains(c.TagName)))
            {
                var paragraph = document.CreateElement("p");
                paragraph.Append([.. div.ChildNodes]);
                div.Replace(paragraph);
            }
            else
            {
                div.Replace([.. div.ChildNodes]);
            }
        }

        var callouts = body.Children.Where(Callouts.IsCallout).ToList();
        foreach (var callout in callouts)
        {
            WrapInline(document, callout);
        }

        foreach (var callout in callouts.Where(c => c.ParentElement == body))
        {
            // The editor writes each line of a callout as its own element: neighbours of one style are one callout.
            while (NextElement(callout) is { } next && Callouts.IsCallout(next) && Callouts.StyleOf(next) == Callouts.StyleOf(callout))
            {
                while (callout.NextSibling != next)
                {
                    body.RemoveChild(callout.NextSibling!);
                }

                callout.Append([.. next.ChildNodes]);
                next.Remove();
            }

            if (string.IsNullOrWhiteSpace(callout.TextContent))
            {
                callout.Remove();
            }
        }
    }

    /// <summary>The next element after <paramref name="element"/> when only white space lies between them.</summary>
    private static IElement? NextElement(IElement element)
    {
        for (var node = element.NextSibling; node is not null; node = node.NextSibling)
        {
            if (node is IElement next)
            {
                return next;
            }

            if (node is not IText text || !string.IsNullOrWhiteSpace(text.Data))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>Puts each run of text and inline elements in a callout in a paragraph of its own.</summary>
    private static void WrapInline(IDocument document, IElement callout)
    {
        List<INode> run = [];
        foreach (var node in callout.ChildNodes.ToList())
        {
            if (node is IElement element && CalloutBlocks.Contains(element.LocalName))
            {
                Flush(node);
            }
            else
            {
                run.Add(node);
            }
        }

        Flush(null);

        void Flush(INode? before)
        {
            if (run.Count == 0)
            {
                return;
            }

            if (run.All(n => n is IText t ? string.IsNullOrWhiteSpace(t.Data) : n is IHtmlBreakRowElement))
            {
                run.ForEach(n => callout.RemoveChild(n));
            }
            else
            {
                var paragraph = document.CreateElement("p");
                callout.InsertBefore(paragraph, before);
                paragraph.Append([.. run]);
            }

            run = [];
        }
    }

    /// <summary>Plain text of a fragment of sanitised HTML.</summary>
    public string ToText(string? html) => Sanitize(html).Text;

    /// <summary>Wraps plain text as one escaped paragraph (for generated and plain-text input).</summary>
    public static string Paragraph(string text) => $"<p>{System.Net.WebUtility.HtmlEncode(text)}</p>";

    private static string ExtractText(IElement root)
    {
        var builder = new StringBuilder();
        Walk(root, builder);
        var lines = builder.ToString().Split('\n')
            .Select(line => string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(line => line.Length > 0);
        return string.Join('\n', lines);
    }

    private static void Walk(INode node, StringBuilder builder)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    builder.Append(text.Data);
                    break;
                case IHtmlBreakRowElement:
                    builder.Append('\n');
                    break;
                case IElement element:
                    var block = BlockTags.Contains(element.TagName);
                    if (block)
                    {
                        builder.Append('\n');
                    }

                    Walk(element, builder);
                    if (block)
                    {
                        builder.Append('\n');
                    }

                    break;
            }
        }
    }
}
