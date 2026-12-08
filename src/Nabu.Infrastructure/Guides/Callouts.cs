using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// EDT-07: how a callout of each style is shown wherever a guide is read: the viewer, the share page, the PDF and the
/// Markdown say what it is in words as well as in colour (WCAG 1.4.1), so no reader depends on the colour.
/// </summary>
public static class Callouts
{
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
