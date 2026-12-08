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
/// which are removed with their content.
/// </summary>
public sealed class RichTextSanitizer
{
    private static readonly string[] AllowedTags = ["p", "br", "strong", "b", "em", "i", "u", "s", "a", "ul", "ol", "li", "code", "pre", "blockquote", "span"];

    private static readonly string[] RemovedWithContent =
        ["script", "style", "template", "noscript", "iframe", "object", "embed", "svg", "math", "head", "title", "textarea", "select", "button"];

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase) { "P", "DIV", "LI", "PRE", "BLOCKQUOTE", "UL", "OL", "H1", "H2", "H3", "H4", "H5", "H6", "TR" };

    private readonly HtmlSanitizer _sanitizer;

    public RichTextSanitizer()
    {
        _sanitizer = new HtmlSanitizer(new HtmlSanitizerOptions
        {
            AllowedTags = new HashSet<string>(AllowedTags, StringComparer.OrdinalIgnoreCase),
            AllowedAttributes = new HashSet<string>(["href"], StringComparer.OrdinalIgnoreCase),
            AllowedSchemes = new HashSet<string>(["http", "https", "mailto"], StringComparer.OrdinalIgnoreCase),
            UriAttributes = new HashSet<string>(["href"], StringComparer.OrdinalIgnoreCase),
            AllowedCssProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            AllowedAtRules = new HashSet<AngleSharp.Css.Dom.CssRuleType>(),
            AllowedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        })
        {
            KeepChildNodes = true,
        };

        _sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is IHtmlAnchorElement anchor)
            {
                anchor.SetAttribute("rel", "noopener noreferrer nofollow");
                anchor.SetAttribute("target", "_blank");
            }
        };
    }

    /// <summary>Sanitises <paramref name="html"/> and extracts its text.</summary>
    public RichText Sanitize(string? html)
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

        _sanitizer.SanitizeDom(document, body);
        var text = ExtractText(body);
        return text.Length == 0 ? RichText.Empty : new RichText(body.InnerHtml.Trim(), text);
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
