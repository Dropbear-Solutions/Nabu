using Nabu.Core.Guides;

namespace Nabu.Web.Pages.Shared;

/// <summary>
/// EDT-07 and PAG-01 (ADR 0074): a callout as <c>_Callout.cshtml</c> shows it, for a guide's callout rows and a page's
/// callout blocks alike: a row is named by <c>data-step-id</c>, a block (<see cref="IsBlock"/>) by <c>data-block-id</c>.
/// </summary>
public sealed record CalloutView(Guid Id, CalloutStyle Style, string Html, string CssClass, bool IsBlock = false)
{
    /// <summary>EDT-07: the Bootstrap colour of each callout style.</summary>
    public static string Variant(CalloutStyle style) => style switch
    {
        CalloutStyle.Tip => "success",
        CalloutStyle.Warning => "warning",
        CalloutStyle.Danger => "danger",
        _ => "primary",
    };
}
