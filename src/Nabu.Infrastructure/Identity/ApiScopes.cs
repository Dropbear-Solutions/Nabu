using Microsoft.Extensions.Localization;

namespace Nabu.Infrastructure.Identity;

/// <summary>An API scope: its name, as tokens and endpoints use it, and what it allows, in the page's language.</summary>
public sealed record ApiScope(string Name, Func<IStringLocalizer, string> Describe);

/// <summary>
/// SEC-08 (ADR 0037): what a personal access token or a workspace API key may do, the one list the token pages, token
/// checks and endpoints use. Every <c>/api/v1</c> endpoint declares the scope it needs; a token reaches only endpoints
/// whose scope it has, and then only what its person (or its key's role and grants) may do. People signed in with the
/// cookie, and the browser extension with its own tokens, are not limited by scopes.
/// </summary>
public static class ApiScopes
{
    /// <summary>The library, search, guides and their steps, images and exports.</summary>
    public const string GuidesRead = "guides:read";

    /// <summary>Creating and changing guides, steps, folders, tags and favourites, and moving them to the trash.</summary>
    public const string GuidesWrite = "guides:write";

    /// <summary>
    /// ADR 0074: pages with their blocks and files, versions, comments and exports. A token with
    /// <see cref="GuidesRead"/> may also read pages (<see cref="Satisfies"/>): tokens made before pages had scopes of
    /// their own keep working.
    /// </summary>
    public const string PagesRead = "pages:read";

    /// <summary>ADR 0074: creating and changing pages; also allowed by <see cref="GuidesWrite"/> (<see cref="Satisfies"/>).</summary>
    public const string PagesWrite = "pages:write";

    /// <summary>Who can open a guide or folder (shares, access) and share links.</summary>
    public const string Sharing = "sharing";

    /// <summary>The recording upload API the browser extension uses.</summary>
    public const string RecordingsWrite = "recordings:write";

    /// <summary>ADM-04 (ADR 0044): reading the workspace's audit log, for its Owners and Admins (a security tool, for example).</summary>
    public const string AuditRead = "audit:read";

    /// <summary>
    /// PRV-03, PRV-05 and PRV-07 (ADR 0042): the workspace's settings that only its Owners and Admins change, such as
    /// redaction, which can delete kept originals: no other scope reaches them.
    /// </summary>
    public const string WorkspaceAdmin = "workspace:admin";

    /// <summary>Every scope, in the order the pages list them.</summary>
    public static IReadOnlyList<ApiScope> All { get; } =
    [
        new(GuidesRead, l => l["Read guides: the library and search, guides with their steps and images, and exports."]),
        new(GuidesWrite, l => l["Change guides: create and edit guides, steps, folders, tags and favourites, and move them to the trash."]),
        new(PagesRead, l => l["Read pages: pages with their blocks and files, versions and comments, and exports."]),
        new(PagesWrite, l => l["Change pages: create and edit pages and their blocks, tags and favourites, and move them to the trash."]),
        new(Sharing, l => l["Share: see and change who can open guides and folders, and share links."]),
        new(RecordingsWrite, l => l["Upload recordings: send recordings to be made into guides, as the browser extension does."]),
        new(AuditRead, l => l["Read the audit log: what happened in the workspace, for its owners and admins."]),
        new(WorkspaceAdmin, l => l["Administer the workspace: its members, invitations and teams, its webhooks, and its redaction settings and rules, for its owners and admins."]),
    ];

    public static bool IsKnown(string? scope) => All.Any(s => string.Equals(s.Name, scope, StringComparison.Ordinal));

    /// <summary>
    /// ADR 0074: whether a token holding <paramref name="held"/> may call an endpoint that needs <paramref name="needed"/>:
    /// the same scope, or the guide scope a page scope grew out of (the guide scopes reached pages before pages had
    /// scopes of their own, so existing tokens keep working).
    /// </summary>
    public static bool Satisfies(string held, string needed) =>
        string.Equals(held, needed, StringComparison.Ordinal)
        || (needed == PagesRead && held == GuidesRead)
        || (needed == PagesWrite && held == GuidesWrite);

    /// <summary>The known scopes among <paramref name="scopes"/>, each once, in the order of <see cref="All"/>.</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string?>? scopes)
    {
        var chosen = (scopes ?? []).Select(s => s?.Trim()).ToHashSet(StringComparer.Ordinal);
        return [.. All.Select(s => s.Name).Where(name => chosen.Contains(name))];
    }

    /// <summary>The scopes as stored: names separated by spaces.</summary>
    public static string Join(IEnumerable<string> scopes) => string.Join(' ', scopes);

    /// <summary>The known scopes of a stored value; a scope no longer known is left out.</summary>
    public static IReadOnlyList<string> Split(string? stored) =>
        Normalize((stored ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
