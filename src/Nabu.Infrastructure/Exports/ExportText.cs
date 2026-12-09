using Microsoft.Extensions.Localization;

namespace Nabu.Infrastructure.Exports;

/// <summary>L10N-01: the words exports write around a guide, in the requester's language.</summary>
internal static class ExportText
{
    /// <summary>
    /// The line under the title, such as "2 steps · by Ada · updated 2026-12-05 · recorded on shop.example.com". One
    /// sentence per variant, so a translation can put its parts in any order. Dates are ISO: unambiguous everywhere.
    /// </summary>
    public static string Details(ExportDocument guide, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(l);
        var updated = ZipExport.FormatDate(guide.UpdatedUtc);
        if (guide.Type == Nabu.Core.Permissions.ItemType.Page)
        {
            // ADR 0074: a page has no steps of its own; the guides on it number theirs.
            return l["By {0} · updated {1}", guide.OwnerName, updated];
        }

        var steps = guide.StepCount == 1 ? l["1 step"].Value : l["{0} steps", guide.StepCount].Value;
        return string.IsNullOrEmpty(guide.SourceDomain)
            ? l["{0} · by {1} · updated {2}", steps, guide.OwnerName, updated]
            : l["{0} · by {1} · updated {2} · recorded on {3}", steps, guide.OwnerName, updated, guide.SourceDomain];
    }
}
