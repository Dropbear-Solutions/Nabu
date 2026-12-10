using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Audit;

/// <summary>ADM-04: the groups the audit log can be filtered by, each a set of event names.</summary>
public enum AuditCategory
{
    All,
    Account,
    Members,
    Sharing,
    Content,
    Comments,
    Exports,
    Privacy,
    Settings,
}

/// <summary>
/// ADM-04: what to show of a workspace's audit log. Times are UTC; the end is exclusive. <see cref="Action"/> is one
/// event name (<c>guide.deleted</c>), when only that action is wanted. <see cref="UnmatchedSignIns"/> adds the failed
/// sign-ins that match no account (ADR 0084), for the readers <see cref="AuditLogService.SeesUnmatchedSignInsAsync"/>
/// allows.
/// </summary>
public sealed record AuditFilter(
    Guid WorkspaceId,
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,
    Guid? PersonId = null,
    AuditCategory Category = AuditCategory.All,
    Guid? TargetId = null,
    string? Action = null,
    bool UnmatchedSignIns = false);

/// <summary>ADM-04: an action the log can be filtered by, described in the reader's language.</summary>
public sealed record AuditActionChoice(string Action, string Description, AuditCategory Category);

/// <summary>
/// ADM-04: an audit entry as people read it. <see cref="ActorName"/> and the target's current name come from the main
/// database when the log is shown; an erased person reads "Deleted user" with the start of their ID (ADM-09).
/// <see cref="ClientIp"/>, <see cref="UserAgent"/> and <see cref="TargetName"/> (the name it had then) are the entry's
/// personal data, which erasure clears.
/// </summary>
public sealed record AuditLogEntry(
    long Id,
    DateTime OccurredUtc,
    string Action,
    string Description,
    AuditCategory Category,
    Guid? ActorUserId,
    string? ActorName,
    string? ActorEmail,
    string TargetType,
    Guid? TargetId,
    string? TargetName,
    IReadOnlyDictionary<string, string> Details,
    string? ClientIp,
    string? UserAgent);

/// <summary>ADM-04: someone the log can be filtered by.</summary>
public sealed record AuditPerson(Guid UserId, string DisplayName, string? Email);

/// <summary>ADM-04: a page of the audit log, newest first; <see cref="Older"/> continues it.</summary>
public sealed record AuditLogPage(IReadOnlyList<AuditLogEntry> Entries, long? Older);

/// <summary>
/// ADM-04 (ADR 0044): a workspace's audit log, for its Owners and Admins. It holds what happened in the workspace, and
/// the account events (signing in, failed sign-ins, password and two-factor changes) of the people who are or were its
/// members. The Owners of the server's workspace (<see cref="AuditOptions.ServerWorkspace"/>) also see the failed
/// sign-ins that match no account (ADR 0084). Entries are read from the audit database, which the application can only
/// append to (ADR 0023), and are paged by ID, newest first. With the audit log switched off
/// (<see cref="AuditOptions.Enabled"/>, testing only) the log is empty.
/// </summary>
public sealed class AuditLogService(AuditDbContext audit, NabuDbContext db, IOptions<AuditOptions> options, IStringLocalizer l)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    /// <summary>The longest action name a filter takes; longer ones match nothing.</summary>
    public const int MaxActionLength = 100;

    /// <summary>The batch the CSV export reads at a time.</summary>
    private const int ExportBatch = 1000;

    /// <summary>The event of a failed sign-in (<see cref="UserSignInFailed"/>).</summary>
    private const string SignInFailed = "user.sign_in_failed";

    private static readonly Dictionary<AuditCategory, string[]> Prefixes = new()
    {
        [AuditCategory.Account] = ["user.", "token."],
        [AuditCategory.Members] = ["member.", "invitation.", "team."],
        [AuditCategory.Sharing] = ["access.", "share.", "link.", "item.ownership_transferred"],
        [AuditCategory.Content] = ["guide.", "folder.", "tag.", "page.", "page_template.", "bulk."],
        [AuditCategory.Comments] = ["comment."],
        [AuditCategory.Exports] = ["export.", "import.", "audit.exported"],
        [AuditCategory.Privacy] = ["image.original_viewed", "redaction.", "redaction_rule.", "workspace.redaction_settings_changed"],
        [AuditCategory.Settings] = ["workspace.", "api_key.", "webhook.", "job."],
    };

    /// <summary>
    /// ADM-04: the name of every event the audit log records (each event that is <see cref="IAuditedEvent"/>), in order.
    /// Read from the events themselves, so a new audited event can be filtered by without a list to keep up to date.
    /// </summary>
    public static IReadOnlyList<string> AuditedActions { get; } =
    [
        .. typeof(DomainEvent).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(IAuditedEvent).IsAssignableFrom(t))
            .Select(t => t.GetCustomAttribute<EventNameAttribute>()?.Name)
            .OfType<string>()
            .Distinct()
            .Order(StringComparer.Ordinal),
    ];

    /// <summary>ADM-04: the actions the log can be filtered by, by category, then by description in the reader's language.</summary>
    public IReadOnlyList<AuditActionChoice> ActionChoices() =>
    [
        .. AuditedActions
            .Select(a => new AuditActionChoice(a, Describe(a), CategoryOf(a)))
            .OrderBy(c => c.Category)
            .ThenBy(c => c.Description, StringComparer.CurrentCultureIgnoreCase),
    ];

    /// <summary>
    /// ADM-04 (ADR 0084): whether someone with <paramref name="role"/> in the workspace also sees the failed sign-ins
    /// that match no account. Such an attempt has no workspace and no person, so it goes to the people who run the
    /// server: the Owners of the workspace <see cref="AuditOptions.ServerWorkspace"/> names, or else of the server's
    /// only workspace. On a server with several workspaces and none named, nobody sees them: one organisation never
    /// learns who knocked at another's door.
    /// </summary>
    public async Task<bool> SeesUnmatchedSignInsAsync(Guid workspaceId, WorkspaceRole role, CancellationToken cancellationToken)
    {
        if (role != WorkspaceRole.Owner || !options.Value.Enabled)
        {
            return false;
        }

        if (options.Value.ServerWorkspace is { } named && !string.IsNullOrWhiteSpace(named))
        {
            var slug = named.Trim().ToLowerInvariant();
            return await db.Workspaces.AnyAsync(w => w.Id == workspaceId && w.Slug == slug, cancellationToken);
        }

        var first = await db.Workspaces.OrderBy(w => w.Id).Select(w => w.Id).Take(2).ToListAsync(cancellationToken);
        return first.Count == 1 && first[0] == workspaceId;
    }

    /// <summary>A page of entries, newest first, older than <paramref name="before"/> when it is given.</summary>
    public async Task<AuditLogPage> ListAsync(AuditFilter filter, long? before, int pageSize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (!options.Value.Enabled)
        {
            return new AuditLogPage([], null);
        }

        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var query = await FilteredAsync(filter, cancellationToken);
        if (before is { } older)
        {
            query = query.Where(e => e.Id < older);
        }

        var rows = await query.OrderByDescending(e => e.Id).Take(pageSize + 1).ToListAsync(cancellationToken);
        var shown = rows.Take(pageSize).ToList();
        return new AuditLogPage(await DescribeAsync(shown, cancellationToken), rows.Count > pageSize ? shown[^1].Id : null);
    }

    /// <summary>Every entry the filter selects, newest first, read a batch at a time (the CSV export).</summary>
    public async IAsyncEnumerable<AuditLogEntry> AllAsync(AuditFilter filter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (!options.Value.Enabled)
        {
            yield break;
        }

        var query = await FilteredAsync(filter, cancellationToken);
        long? before = null;
        while (true)
        {
            var batch = await (before is { } older ? query.Where(e => e.Id < older) : query)
                .OrderByDescending(e => e.Id).Take(ExportBatch).ToListAsync(cancellationToken);
            foreach (var entry in await DescribeAsync(batch, cancellationToken))
            {
                yield return entry;
            }

            if (batch.Count < ExportBatch)
            {
                yield break;
            }

            before = batch[^1].Id;
        }
    }

    /// <summary>What an action means, in the current language; an action this version does not know reads as its name.</summary>
    public string Describe(string action) => Describe(action, l);

    /// <summary>What an action means, in <paramref name="l"/>'s language; an action this version does not know reads as its name.</summary>
    public static string Describe(string action, IStringLocalizer l) => action switch
    {
        "access.granted" => l["Access given"],
        "access.removed" => l["Access removed"],
        "api_key.created" => l["API key created"],
        "api_key.deleted" => l["API key deleted"],
        "api_key.revoked" => l["API key revoked"],
        "audit.exported" => l["Audit log downloaded"],
        "bulk.finished" => l["Action on several guides finished"],
        "comment.deleted" => l["Comment deleted"],
        "export.requested" => l["Guide exported"],
        "export.workspace" => l["Workspace exported"],
        "import.workspace" => l["Workspace imported"],
        "folder.approvals_changed" => l["Folder approvals changed"],
        "folder.deleted" => l["Folder moved to the trash"],
        "folder.moved" => l["Folder moved"],
        "folder.purged" => l["Folder deleted for good"],
        "folder.restored" => l["Folder restored from the trash"],
        "folder.restriction_changed" => l["Folder restriction changed"],
        "guide.deleted" => l["Guide moved to the trash"],
        "guide.moved" => l["Guide moved"],
        "guide.purged" => l["Guide deleted for good"],
        "guide.restored" => l["Guide restored from the trash"],
        "guide.review_decided" => l["Guide review decided"],
        "guide.review_requested" => l["Guide sent for review"],
        "guide.review_withdrawn" => l["Guide review withdrawn"],
        "guide.status_changed" => l["Guide status changed"],
        "guide.version_restored" => l["Guide restored to an older version"],
        "image.original_viewed" => l["Original screenshot opened"],
        "page.deleted" => l["Page moved to the trash"],
        "page.moved" => l["Page moved"],
        "page.purged" => l["Page deleted for good"],
        "page.restored" => l["Page restored from the trash"],
        "page.review_decided" => l["Page review decided"],
        "page.review_requested" => l["Page sent for review"],
        "page.review_withdrawn" => l["Page review withdrawn"],
        "page.status_changed" => l["Page status changed"],
        "page.version_restored" => l["Page restored to an older version"],
        "page_template.deleted" => l["Page template deleted"],
        "page_template.saved" => l["Page template saved"],
        "invitation.revoked" => l["Invitation withdrawn"],
        "item.ownership_transferred" => l["Guide given to someone else"],
        "job.retried" => l["Failed background work tried again"],
        "link.changed" => l["Share link changed"],
        "link.revoked" => l["Share link turned off"],
        "link.protection_changed" => l["Share link password or expiry changed"],
        "link.embed_sites_changed" => l["Sites that may show a share link changed"],
        "link.revoked_all" => l["Every share link turned off at once"],
        "member.deactivated" => l["Member deactivated"],
        "member.invited" => l["Member invited"],
        "member.joined" => l["Member joined"],
        "member.reactivated" => l["Member reactivated"],
        "member.removed" => l["Member removed"],
        "member.role_changed" => l["Role changed"],
        "member.signed_out" => l["Member signed out everywhere"],
        "redaction.review_finished" => l["Redaction review finished"],
        "redaction_rule.created" => l["Redaction rule added"],
        "redaction_rule.changed" => l["Redaction rule changed"],
        "redaction_rule.deleted" => l["Redaction rule deleted"],
        "workspace.redaction_settings_changed" => l["Redaction settings changed"],
        "share.created" => l["Guide shared"],
        "share.removed" => l["Share removed"],
        "tag.deleted" => l["Tag deleted"],
        "tag.renamed" => l["Tag renamed"],
        "team.created" => l["Team created"],
        "team.deleted" => l["Team deleted"],
        "team.member_added" => l["Added to a team"],
        "team.member_removed" => l["Removed from a team"],
        "team.renamed" => l["Team renamed"],
        "token.created" => l["Personal access token created"],
        "token.revoked" => l["Personal access token revoked"],
        "user.created" => l["Account created"],
        "user.data_exported" => l["Personal data downloaded"],
        "user.erased" => l["Personal data erased"],
        "user.login_linked" => l["Sign-in provider linked"],
        "user.login_unlinked" => l["Sign-in provider unlinked"],
        "user.password_changed" => l["Password changed"],
        "user.password_reset" => l["Password reset"],
        "user.recovery_code_used" => l["Recovery code used"],
        "user.sign_in_failed" => l["Sign-in failed"],
        "user.signed_in" => l["Signed in"],
        "user.signed_out" => l["Signed out"],
        "user.two_factor_changed" => l["Two-factor sign-in changed"],
        "webhook.changed" => l["Webhook changed"],
        "webhook.created" => l["Webhook created"],
        "webhook.deleted" => l["Webhook deleted"],
        "webhook.secret_rotated" => l["Webhook given a new signing key"],
        "workspace.created" => l["Workspace created"],
        "workspace.settings_changed" => l["Workspace settings changed"],
        _ => action,
    };

    /// <summary>The category an action belongs to (<see cref="AuditCategory.All"/> when none does).</summary>
    public static AuditCategory CategoryOf(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        foreach (var (category, prefixes) in Prefixes)
        {
            if (prefixes.Any(p => action.StartsWith(p, StringComparison.Ordinal)))
            {
                return category;
            }
        }

        return AuditCategory.All;
    }

    private async Task<IQueryable<AuditEntry>> FilteredAsync(AuditFilter filter, CancellationToken cancellationToken)
    {
        // Account events have no workspace: they belong to the log of every workspace the person is or was a member of:
        // the memberships there are, and (ADM-09) everyone the log says joined, whose membership may since have been
        // erased with the rest of their data.
        var members = await db.WorkspaceMembers.IgnoreQueryFilters()
            .Where(m => m.WorkspaceId == filter.WorkspaceId)
            .Select(m => m.UserId)
            .ToListAsync(cancellationToken);
        var joined = await audit.AuditEntries.AsNoTracking()
            .Where(e => e.Action == "member.joined" && e.WorkspaceId == filter.WorkspaceId && e.ActorUserId != null)
            .Select(e => e.ActorUserId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);
        members = [.. members.Union(joined)];

        // ADR 0084: and, for the people who run the server, the failed sign-ins that match no account at all.
        var unmatched = filter.UnmatchedSignIns;
        var query = audit.AuditEntries.AsNoTracking().Where(e =>
            e.WorkspaceId == filter.WorkspaceId
            || (e.WorkspaceId == null
                && ((e.ActorUserId != null && members.Contains(e.ActorUserId.Value))
                    || (e.TargetType == "User" && e.TargetId != null && members.Contains(e.TargetId.Value))
                    || (unmatched && e.Action == SignInFailed && e.ActorUserId == null && e.TargetId == null))));
        if (filter.FromUtc is { } from)
        {
            query = query.Where(e => e.OccurredUtc >= from);
        }

        if (filter.ToUtc is { } to)
        {
            query = query.Where(e => e.OccurredUtc < to);
        }

        if (filter.PersonId is { } person)
        {
            query = query.Where(e => e.ActorUserId == person || (e.TargetType == "User" && e.TargetId == person));
        }

        if (filter.TargetId is { } target)
        {
            query = query.Where(e => e.TargetId == target);
        }

        // ADM-04: one action, by its exact name.
        if (filter.Action is { Length: > 0 } action)
        {
            query = action.Length > MaxActionLength ? query.Where(e => false) : query.Where(e => e.Action == action);
        }

        if (filter.Category != AuditCategory.All && Prefixes.TryGetValue(filter.Category, out var prefixes))
        {
            query = query.Where(MatchesAny(prefixes));
        }

        return query;
    }

    /// <summary><c>Action LIKE 'p1%' OR Action LIKE 'p2%' …</c> for the category's prefixes.</summary>
    private static System.Linq.Expressions.Expression<Func<AuditEntry, bool>> MatchesAny(string[] prefixes)
    {
        var entry = System.Linq.Expressions.Expression.Parameter(typeof(AuditEntry), "e");
        var action = System.Linq.Expressions.Expression.Property(entry, nameof(AuditEntry.Action));
        var startsWith = typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string)])!;
        System.Linq.Expressions.Expression? body = null;
        foreach (var prefix in prefixes)
        {
            var test = System.Linq.Expressions.Expression.Call(action, startsWith, System.Linq.Expressions.Expression.Constant(prefix));
            body = body is null ? test : System.Linq.Expressions.Expression.OrElse(body, test);
        }

        return System.Linq.Expressions.Expression.Lambda<Func<AuditEntry, bool>>(body!, entry);
    }

    /// <summary>Adds names (from the main database), personal data and descriptions to entries.</summary>
    private async Task<IReadOnlyList<AuditLogEntry>> DescribeAsync(List<AuditEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return [];
        }

        var people = entries.Select(e => e.ActorUserId).OfType<Guid>().Distinct().ToList();
        var names = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => people.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.Email, Erased = u.ErasedUtc != null })
            .ToDictionaryAsync(u => u.Id, cancellationToken);
        var messages = entries.Select(e => e.OutboxMessageId).ToList();
        var personal = await db.AuditPersonalData.AsNoTracking()
            .Where(p => messages.Contains(p.OutboxMessageId))
            .ToDictionaryAsync(p => p.OutboxMessageId, cancellationToken);

        return [.. entries.Select(e =>
        {
            // ADM-09: an erased person keeps only their ID.
            var actor = e.ActorUserId is { } id && names.TryGetValue(id, out var found) && !found.Erased ? found : null;
            personal.TryGetValue(e.OutboxMessageId, out var data);
            return new AuditLogEntry(
                e.Id,
                e.OccurredUtc,
                e.Action,
                Describe(e.Action),
                CategoryOf(e.Action),
                e.ActorUserId,
                e.ActorUserId is { } actorId ? actor?.DisplayName ?? DeletedUser(actorId) : null,
                actor?.Email,
                e.TargetType,
                e.TargetId,
                data?.TargetName,
                Details(e.DetailsJson),
                data?.ClientIp,
                data?.UserAgent);
        })];
    }

    /// <summary>Everyone who is or was a member of the workspace, by name, to filter the log by.</summary>
    public async Task<IReadOnlyList<AuditPerson>> PeopleAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        await (from m in db.WorkspaceMembers.IgnoreQueryFilters()
               join u in db.Users.IgnoreQueryFilters() on m.UserId equals u.Id
               where m.WorkspaceId == workspaceId
               orderby u.DisplayName, u.Email
               select new AuditPerson(u.Id, u.DisplayName, u.Email))
            .AsNoTracking()
            .ToListAsync(cancellationToken);

    /// <summary>ADM-09: how an erased person appears: their ID stays in the log, their name is gone.</summary>
    public string DeletedUser(Guid id) => l["Deleted user #{0}", id.ToString("N")[..8]];

    private static Dictionary<string, string> Details(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return new Dictionary<string, string>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<string, string> { ["details"] = json };
        }
    }
}
