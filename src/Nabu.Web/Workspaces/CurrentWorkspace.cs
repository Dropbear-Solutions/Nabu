using Microsoft.Extensions.Options;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Accounts;
using Nabu.Web.Guides;

namespace Nabu.Web.Workspaces;

/// <summary>The signed-in user's workspace for this request, and every workspace they belong to.</summary>
public sealed record WorkspaceSession(Guid UserId, MembershipInfo Current, IReadOnlyList<MembershipInfo> All)
{
    public Guid WorkspaceId => Current.WorkspaceId;

    public WorkspaceRole Role => Current.Role;

    public bool IsAdmin => WorkspacePermissions.CanManageMembers(Role);

    /// <summary>USR-11 (ADR 0034): the workspace's name in library and admin addresses (<c>/w/{slug}</c>).</summary>
    public string Slug => Current.Slug;

    /// <summary>SEC-03 (ADR 0036): the person signs in with a password and has not set up two-factor sign-in.</summary>
    public bool TwoFactorMissing { get; init; }

    /// <summary>SEC-03: the person must set up two-factor sign-in before entering the current workspace.</summary>
    public bool MustSetUpTwoFactor => MustSetUpTwoFactorFor(WorkspaceId);

    /// <summary>SEC-03: the person must set up two-factor sign-in before entering <paramref name="workspaceId"/>.</summary>
    public bool MustSetUpTwoFactorFor(Guid workspaceId) =>
        TwoFactorMissing && All.Any(m => m.WorkspaceId == workspaceId && m.RequiresTwoFactor);

    /// <summary>SEC-03: the workspaces that want two-factor sign-in of this person, by name.</summary>
    public IReadOnlyList<string> RequiringTwoFactor => [.. All.Where(m => m.RequiresTwoFactor).Select(m => m.WorkspaceName)];
}

/// <summary>
/// Resolves the workspace of this request from the database on every request (so role changes and removals apply at
/// once), among the workspaces the person is an active member of. USR-11 (ADR 0034), in this order: the workspace a
/// library or admin address names (<c>/w/{slug}/…</c>); the one an API client names in the <see cref="HeaderName"/>
/// header (the extension, and the scripts of a page, which name the page's workspace); a guide's own workspace on its
/// pages; otherwise the current workspace: the last one whose address the person opened, remembered in a cookie, or
/// their first.
/// </summary>
public sealed class CurrentWorkspace(IHttpContextAccessor http, WorkspaceService workspaces, WorkspaceSlugs slugs, IOptions<LocalAccountOptions> local)
{
    public const string CookieName = "__Host-nabu-ws";

    /// <summary>Names the workspace for an API call; a workspace the caller is not a member of means none.</summary>
    public const string HeaderName = "X-Nabu-Workspace";

    private Task<WorkspaceSession?>? _session;
    private Task<(IReadOnlyList<MembershipInfo> All, bool TwoFactorMissing)?>? _memberships;
    private Guid? _preferred;

    public Task<WorkspaceSession?> GetAsync(CancellationToken cancellationToken = default) => _session ??= LoadAsync(cancellationToken);

    /// <summary>
    /// SEC-03 (ADR 0036): whether the signed-in person must set up two-factor sign-in before entering
    /// <paramref name="workspaceId"/>, whichever workspace this request is about (a guide's own, for example).
    /// </summary>
    public async Task<bool> MustSetUpTwoFactorAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await MembershipsAsync(cancellationToken) is { TwoFactorMissing: true } memberships
        && memberships.All.Any(m => m.WorkspaceId == workspaceId && m.RequiresTwoFactor);

    /// <summary>The session, if this request has worked it out already; for code that cannot wait, such as link generation.</summary>
    public WorkspaceSession? Resolved => _session is { IsCompletedSuccessfully: true } loaded ? loaded.Result : null;

    /// <summary>Remembers <paramref name="workspaceId"/> as the user's current workspace, from this request on.</summary>
    public void Prefer(Guid workspaceId)
    {
        _preferred = workspaceId;

        // The person may have just joined it (an accepted invitation), so the memberships are read again too.
        _session = null;
        _memberships = null;
        Remember(workspaceId);
    }

    /// <summary>USR-11: remembers <paramref name="workspaceId"/> as the user's current workspace if it is not already.</summary>
    public void Remember(Guid workspaceId)
    {
        var context = http.HttpContext;
        if (context is null || (Guid.TryParse(context.Request.Cookies[CookieName], out var remembered) && remembered == workspaceId))
        {
            return;
        }

        context.Response.Cookies.Append(CookieName, workspaceId.ToString("N"), new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            MaxAge = TimeSpan.FromDays(365),
        });
    }

    /// <summary>Works the session out again when it is next asked for (a status page shown in place of a missing workspace).</summary>
    public void Forget()
    {
        _session = null;
        _memberships = null;
    }

    private Task<(IReadOnlyList<MembershipInfo> All, bool TwoFactorMissing)?> MembershipsAsync(CancellationToken cancellationToken) =>
        _memberships ??= LoadMembershipsAsync(cancellationToken);

    /// <summary>
    /// Every workspace the person is an active member of, and whether they must still set up two-factor sign-in
    /// (SEC-03): only asked of the database when a workspace, or the server (<c>Require2fa</c>), wants it.
    /// </summary>
    private async Task<(IReadOnlyList<MembershipInfo> All, bool TwoFactorMissing)?> LoadMembershipsAsync(CancellationToken cancellationToken)
    {
        if (http.HttpContext?.User.FindUserId() is not { } userId)
        {
            return null;
        }

        var memberships = await workspaces.GetMembershipsAsync(userId, cancellationToken);
        if (local.Value.Require2fa)
        {
            memberships = [.. memberships.Select(m => m with { RequiresTwoFactor = true })];
        }

        var missing = local.Value.Enabled
            && memberships.Any(m => m.RequiresTwoFactor)
            && await workspaces.SignsInWithPasswordOnlyAsync(userId, cancellationToken);
        return (memberships, missing);
    }

    private async Task<WorkspaceSession?> LoadAsync(CancellationToken cancellationToken)
    {
        var context = http.HttpContext;
        if (context?.User.FindUserId() is not { } userId || await MembershipsAsync(cancellationToken) is not { } loaded)
        {
            return null;
        }

        var memberships = loaded.All;
        if (memberships.Count == 0)
        {
            return null;
        }

        if (memberships.Any(m => m.Slug.Length == 0))
        {
            // USR-11: a workspace made by a server of an earlier version gets its slug at its first use.
            var filled = new List<MembershipInfo>(memberships.Count);
            foreach (var membership in memberships)
            {
                filled.Add(membership.Slug.Length > 0 ? membership : membership with { Slug = await slugs.AssignAsync(membership.WorkspaceId, cancellationToken) });
            }

            memberships = filled;
        }

        if (WorkspaceRoutes.SlugInAddress(context) is { } slug)
        {
            var named = memberships.FirstOrDefault(m => string.Equals(m.Slug, slug, StringComparison.OrdinalIgnoreCase));
            return named is null ? null : new WorkspaceSession(userId, named, memberships) { TwoFactorMissing = loaded.TwoFactorMissing };
        }

        if (context.Request.Headers.TryGetValue(HeaderName, out var header))
        {
            var requested = Guid.TryParse(header.ToString(), out var requestedId) ? memberships.FirstOrDefault(m => m.WorkspaceId == requestedId) : null;
            return requested is null ? null : new WorkspaceSession(userId, requested, memberships) { TwoFactorMissing = loaded.TwoFactorMissing };
        }

        if (context.Features.Get<GuideAccessFeature>()?.Access is { } guide && memberships.FirstOrDefault(m => m.WorkspaceId == guide.Guide.WorkspaceId) is { } own)
        {
            return new WorkspaceSession(userId, own, memberships) { TwoFactorMissing = loaded.TwoFactorMissing };
        }

        var remembered = _preferred ?? (Guid.TryParse(context.Request.Cookies[CookieName], out var id) ? id : null);
        var preferred = memberships.FirstOrDefault(m => m.WorkspaceId == remembered);
        return new WorkspaceSession(userId, preferred ?? memberships[0], memberships) { TwoFactorMissing = loaded.TwoFactorMissing };
    }
}
