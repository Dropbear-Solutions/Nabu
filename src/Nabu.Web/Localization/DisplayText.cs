using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-01 (ADR 0029): the words shown for values that are stored as enums. Each is a literal key, so the resource
/// file lists it; never localise <c>value.ToString()</c>.
/// </summary>
public static class DisplayText
{
    public static string Role(this IStringLocalizer l, WorkspaceRole role)
    {
        ArgumentNullException.ThrowIfNull(l);
        return role switch
        {
            WorkspaceRole.Owner => l["Owner"],
            WorkspaceRole.Admin => l["Admin"],
            WorkspaceRole.Editor => l["Editor"],
            WorkspaceRole.Viewer => l["Viewer"],
            WorkspaceRole.Guest => l["Guest"],
            _ => role.ToString(),
        };
    }

    /// <summary>What a role can do, as a sentence starting with the role's name.</summary>
    public static string RoleDescription(this IStringLocalizer l, WorkspaceRole role)
    {
        ArgumentNullException.ThrowIfNull(l);
        return role switch
        {
            WorkspaceRole.Owner => l["Owner: full control, including other owners."],
            WorkspaceRole.Admin => l["Admin: manages members, settings and every guide."],
            WorkspaceRole.Editor => l["Editor: records guides, reads the workspace's guides and edits those shared with them."],
            WorkspaceRole.Viewer => l["Viewer: reads the workspace's guides and those shared with them."],
            _ => l["Guest: from outside, reads only what is shared with them."],
        };
    }

    public static string Status(this IStringLocalizer l, GuideStatus status)
    {
        ArgumentNullException.ThrowIfNull(l);
        return status switch
        {
            GuideStatus.Draft => l["Draft"],
            GuideStatus.Published => l["Published"],
            GuideStatus.InReview => l["In review"],
            GuideStatus.Archived => l["Archived"],
            _ => status.ToString(),
        };
    }

    public static string Access(this IStringLocalizer l, AccessLevel level)
    {
        ArgumentNullException.ThrowIfNull(l);
        return level switch
        {
            AccessLevel.None => l["No access"],
            AccessLevel.View => l["Can view"],
            AccessLevel.Comment => l["Can comment"],
            AccessLevel.Edit => l["Can edit"],
            AccessLevel.Manage => l["Can manage"],
            _ => level.ToString(),
        };
    }
}

/// <summary>L10N-01 (ADR 0029): translated text that carries its own markup.</summary>
public static class HtmlText
{
    /// <summary>
    /// The text for <paramref name="key"/> with its markup kept (it comes from the resources, which are reviewed) and
    /// every argument HTML-encoded, for sentences such as "Signed in as &lt;strong&gt;{0}&lt;/strong&gt;".
    /// </summary>
    public static Microsoft.AspNetCore.Html.IHtmlContent Html(this IStringLocalizer l, string key, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(args);
        var encoded = args.Select(a => (object)System.Text.Encodings.Web.HtmlEncoder.Default.Encode(Convert.ToString(a, System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty)).ToArray();
        return new Microsoft.AspNetCore.Html.HtmlString(string.Format(System.Globalization.CultureInfo.CurrentCulture, l[key].Value, encoded));
    }
}
