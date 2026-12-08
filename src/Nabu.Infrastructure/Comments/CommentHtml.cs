using AngleSharp.Html.Dom;
using Ganss.Xss;
using Nabu.Core.Comments;

namespace Nabu.Infrastructure.Comments;

/// <summary>
/// COL-01 (ADR 0040, SEC-14): renders a comment's Markdown-lite and sanitises the result with an allow-list of exactly
/// the elements <see cref="MarkdownLite"/> writes. The renderer already encodes everything typed; this is the second
/// line of defence, so a future change to the renderer cannot let markup through.
/// </summary>
public sealed class CommentHtml
{
    private readonly HtmlSanitizer _sanitizer;

    public CommentHtml()
    {
        _sanitizer = new HtmlSanitizer(new HtmlSanitizerOptions
        {
            AllowedTags = new HashSet<string>(["p", "br", "ul", "ol", "li", "strong", "em", "code", "a", "span"], StringComparer.OrdinalIgnoreCase),
            AllowedAttributes = new HashSet<string>(["href", "class", "data-user-id"], StringComparer.OrdinalIgnoreCase),
            AllowedSchemes = new HashSet<string>(["http", "https", "mailto"], StringComparer.OrdinalIgnoreCase),
            UriAttributes = new HashSet<string>(["href"], StringComparer.OrdinalIgnoreCase),
            AllowedCssProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            AllowedAtRules = new HashSet<AngleSharp.Css.Dom.CssRuleType>(),
            AllowedClasses = new HashSet<string>(["mention"], StringComparer.OrdinalIgnoreCase),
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

    /// <summary>The comment as HTML; <paramref name="nameOf"/> gives a mentioned person's current name.</summary>
    public string Render(string? source, Func<Guid, string?>? nameOf = null) =>
        string.IsNullOrWhiteSpace(source) ? string.Empty : _sanitizer.Sanitize(MarkdownLite.ToHtml(source, nameOf));
}
