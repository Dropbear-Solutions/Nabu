using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// EDT-07: how a callout of each style is shown wherever a guide is read: the viewer, the share page, the PDF and the
/// Markdown say what it is in words as well as in colour (WCAG 1.4.1), so no reader depends on the colour.
/// A callout is a row between steps, or (ADR 0077) part of a step's text: a top-level
/// <c>&lt;div class="nabu-callout" data-callout="tip"&gt;</c> of paragraphs in the step's stored HTML.
/// </summary>
public static class Callouts
{
    /// <summary>ADR 0077: the class of a callout inside a step's text.</summary>
    public const string ClassName = "nabu-callout";

    /// <summary>ADR 0077: the attribute that holds the style of a callout inside a step's text.</summary>
    public const string StyleAttribute = "data-callout";

    /// <summary>The style named <paramref name="name"/> (<c>tip</c>, <c>note</c>, <c>warning</c> or <c>danger</c>), or null.</summary>
    public static CalloutStyle? Parse(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "tip" => CalloutStyle.Tip,
        "note" => CalloutStyle.Note,
        "warning" => CalloutStyle.Warning,
        "danger" => CalloutStyle.Danger,
        _ => null,
    };

    /// <summary>ADR 0077: whether <paramref name="element"/> is a callout inside a step's (sanitised) text.</summary>
    public static bool IsCallout(IElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.LocalName == "div" && element.ClassList.Contains(ClassName) && Parse(element.GetAttribute(StyleAttribute)) is not null;
    }

    /// <summary>The style of a callout inside a step's text (<see cref="IsCallout"/>).</summary>
    public static CalloutStyle StyleOf(IElement element) => Parse(element?.GetAttribute(StyleAttribute)) ?? CalloutStyle.Note;

    /// <summary>
    /// EDT-07, AI-02 (ADR 0077): a step's stored text split into what the step says and the callouts inside it, each as
    /// stored HTML, so that a new wording of the step (an AI suggestion) can keep the step's callouts as they are.
    /// Text without callouts comes back whole, with no callouts.
    /// </summary>
    public static (string Text, string Callouts) Split(string? html)
    {
        if (string.IsNullOrEmpty(html) || !html.Contains(ClassName, StringComparison.Ordinal))
        {
            return (html ?? string.Empty, string.Empty);
        }

        using var document = new HtmlParser().ParseDocument("<!doctype html><html><body></body></html>");
        var body = document.Body!;
        body.InnerHtml = html;
        var callouts = body.Children.Where(IsCallout).ToList();
        var kept = string.Concat(callouts.Select(c => c.OuterHtml));
        foreach (var callout in callouts)
        {
            callout.Remove();
        }

        return (body.InnerHtml, kept);
    }

    /// <summary>
    /// EDT-07 (ADR 0077): a step's sanitised text as readers see it. Each callout in it says what it is in words, with
    /// <paramref name="labelTag"/> holding the label, and gets the classes <c>callout callout-{style}</c> and the role
    /// <c>note</c>; with <paramref name="icons"/> the label starts with the style's Bootstrap Icons glyph.
    /// Text without callouts comes back as it is.
    /// </summary>
    public static string ForReaders(string? html, IStringLocalizer l, bool icons = false, string labelTag = "strong")
    {
        ArgumentNullException.ThrowIfNull(l);
        if (string.IsNullOrEmpty(html) || !html.Contains(ClassName, StringComparison.Ordinal))
        {
            return html ?? string.Empty;
        }

        using var document = new HtmlParser().ParseDocument("<!doctype html><html><body></body></html>");
        var body = document.Body!;
        body.InnerHtml = html;
        foreach (var callout in body.Children.Where(IsCallout).ToList())
        {
            var style = StyleOf(callout);
            callout.RemoveAttribute(StyleAttribute);
            callout.ClassName = $"callout callout-{Name(style)}";
            callout.SetAttribute("role", "note");
            var label = document.CreateElement(labelTag);
            label.ClassName = "callout-label";
            label.InnerHtml = (icons ? $"<i class=\"bi {Icon(style)} me-1\" aria-hidden=\"true\"></i>" : string.Empty)
                + WebUtility.HtmlEncode(Label(style, l));
            callout.Prepend(label);
        }

        return body.InnerHtml;
    }

    /// <summary>The word that starts a callout ("Tip", "Warning"…), in the reader's language.</summary>
    public static string Label(CalloutStyle style, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        return style switch
        {
            CalloutStyle.Tip => l["Tip"],
            CalloutStyle.Warning => l["Warning"],
            CalloutStyle.Danger => l["Danger"],
            _ => l["Note"],
        };
    }

    /// <summary>The Bootstrap Icons glyph of the style.</summary>
    public static string Icon(CalloutStyle style) => style switch
    {
        CalloutStyle.Tip => "bi-lightbulb",
        CalloutStyle.Warning => "bi-exclamation-triangle",
        CalloutStyle.Danger => "bi-exclamation-octagon",
        _ => "bi-info-circle",
    };

    /// <summary>The style's name in CSS classes and files: <c>tip</c>, <c>note</c>, <c>warning</c> or <c>danger</c>.</summary>
    public static string Name(CalloutStyle style) => (Enum.IsDefined(style) ? style : CalloutStyle.Note).ToString().ToLowerInvariant();
}
