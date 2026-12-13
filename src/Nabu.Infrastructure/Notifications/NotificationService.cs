using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Comments;
using Nabu.Core.Common;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Notifications;

/// <summary>
/// COL-06: a notification as the bell, the notifications page, the API and emails show it, in the current culture.
/// <see cref="ItemName"/>, <see cref="Excerpt"/> and <see cref="Url"/> are null once the person can no longer open the
/// item (it was deleted, or their access ended), so a notification never tells anyone more than they may see now.
/// <see cref="Url"/> is relative to the server.
/// </summary>
public sealed record NotificationView(
    Guid Id,
    string Type,
    string Text,
    Guid? ActorId,
    string? ActorName,
    ItemType? ItemType,
    Guid? ItemId,
    string? ItemName,
    Guid? CommentId,
    string? Excerpt,
    string? Url,
    DateTime CreatedUtc,
    DateTime? ReadUtc);

/// <summary>COL-06: one page of a person's notifications, newest first, with how many are unread in all.</summary>
public sealed record NotificationPage(IReadOnlyList<NotificationView> Items, int Page, int PageSize, bool HasMore, int Unread);

/// <summary>COL-06: how a person is emailed about one type of notification, with the type's name and what it is about.</summary>
public sealed record NotificationPreferenceView(string Type, string Name, string Description, NotificationEmail Email, NotificationEmail Default);

/// <summary>
/// COL-06 (ADR 0041): a person's notifications (the bell, the notifications page and <c>/api/v1/notifications</c>)
/// and their email preferences. A person only ever reaches their own notifications, and only those of workspaces they
/// are an active member of: a deactivated membership counts as none (ADR 0035), and a token limited to one workspace
/// sees that workspace's only (ADR 0037). A workspace that requires two-factor sign-in shows its notifications only
/// once the person has set it up (SEC-03, ADR 0036), as it shows its guides. Anything else is "not found".
/// </summary>
public sealed class NotificationService(
    NabuDbContext db,
    IPermissionService permissions,
    INotificationNotifier notifier,
    IOptions<LocalAccountOptions> localAccounts,
    TimeProvider time,
    IStringLocalizer l)
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 50;

    /// <summary>The longest comment excerpt shown with a notification, in characters.</summary>
    public const int ExcerptLength = 200;

    private const int MaxPage = 10_000;

    /// <summary>
    /// The notifications <paramref name="userId"/> may see: their own, in workspaces they are an active member of (the
    /// named query filters on memberships apply: <see cref="QueryFilters.ActiveMembers"/> and the token's workspace),
    /// leaving out those of workspaces they may not enter before setting up two-factor sign-in (SEC-03).
    /// </summary>
    internal IQueryable<Notification> Visible(Guid userId)
    {
        var visible = db.Notifications.AsNoTracking().Where(n => n.UserId == userId
            && (n.WorkspaceId == null || db.WorkspaceMembers.Any(m => m.WorkspaceId == n.WorkspaceId && m.UserId == userId)));
        var local = localAccounts.Value;
        if (!local.Enabled)
        {
            return visible;
        }

        // As CurrentWorkspace decides it: an account with a password and no two-factor sign-in sees nothing of a
        // workspace that requires it, or of any workspace when the server does (Require2fa). One query all the same.
        var everywhere = local.Require2fa;
        return visible.Where(n => n.WorkspaceId == null
            || !db.Users.Any(u => u.Id == userId && u.PasswordHash != null && !u.TwoFactorEnabled)
            || (!everywhere && !db.Workspaces.Any(w => w.Id == n.WorkspaceId && w.RequireTwoFactor)));
    }

    /// <summary>How many of the notifications <paramref name="userId"/> may see are unread.</summary>
    public Task<int> UnreadCountAsync(Guid userId, CancellationToken cancellationToken) =>
        Visible(userId).CountAsync(n => n.ReadUtc == null, cancellationToken);

    /// <summary>A page of the person's notifications, newest first; only the unread ones when <paramref name="unreadOnly"/>.</summary>
    public async Task<NotificationPage> ListAsync(Guid userId, bool unreadOnly, int page, int pageSize, CancellationToken cancellationToken)
    {
        page = Math.Clamp(page, 1, MaxPage);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var query = Visible(userId);
        if (unreadOnly)
        {
            query = query.Where(n => n.ReadUtc == null);
        }

        var rows = await query.OrderByDescending(n => n.CreatedUtc).ThenByDescending(n => n.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken);
        var items = await DescribeAsync(userId, [.. rows.Take(pageSize)], cancellationToken);
        return new NotificationPage(items, page, pageSize, rows.Count > pageSize, await UnreadCountAsync(userId, cancellationToken));
    }

    /// <summary>Marks one of the person's notifications read. False when it is not theirs to see (the caller answers 404).</summary>
    public async Task<bool> MarkReadAsync(Guid userId, Guid notificationId, CancellationToken cancellationToken)
    {
        if (!await Visible(userId).AnyAsync(n => n.Id == notificationId, cancellationToken))
        {
            return false;
        }

        var now = time.GetUtcNow().UtcDateTime;
        if (await db.Notifications.Where(n => n.Id == notificationId && n.UserId == userId && n.ReadUtc == null)
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.ReadUtc, now), cancellationToken) > 0)
        {
            await notifier.NotificationsChangedAsync([userId], cancellationToken);
        }

        return true;
    }

    /// <summary>Marks every notification the person may see read; returns how many were unread.</summary>
    public async Task<int> MarkAllReadAsync(Guid userId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var ids = Visible(userId).Where(n => n.ReadUtc == null).Select(n => n.Id);
        var marked = await db.Notifications.Where(n => ids.Contains(n.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.ReadUtc, now), cancellationToken);
        if (marked > 0)
        {
            await notifier.NotificationsChangedAsync([userId], cancellationToken);
        }

        return marked;
    }

    /// <summary>How the person is emailed about each type of notification, in the order of <see cref="NotificationTypes.All"/>.</summary>
    public async Task<IReadOnlyList<NotificationPreferenceView>> GetPreferencesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var chosen = await db.NotificationPreferences.AsNoTracking()
            .Where(p => p.UserId == userId)
            .ToDictionaryAsync(p => p.Type, p => p.Email, StringComparer.Ordinal, cancellationToken);
        return [.. NotificationTypes.All.Select(type => new NotificationPreferenceView(
            type,
            TypeName(type),
            TypeDescription(type),
            chosen.TryGetValue(type, out var email) && Enum.IsDefined(email) ? email : NotificationTypes.DefaultEmail(type),
            NotificationTypes.DefaultEmail(type)))];
    }

    /// <summary>
    /// Changes how the person is emailed about the types named; others stay as they are. Choosing a type's default
    /// removes the person's own choice, so "no choice" and "the default" are one thing. Unknown types and choices are
    /// refused, and nothing is saved.
    /// </summary>
    public async Task<OperationResult> SetPreferencesAsync(Guid userId, IReadOnlyDictionary<string, NotificationEmail> choices, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(choices);
        foreach (var (type, email) in choices)
        {
            if (!NotificationTypes.All.Contains(type, StringComparer.Ordinal))
            {
                return OperationResult.Fail(l["There is no notification of the type “{0}”.", type]);
            }

            if (!Enum.IsDefined(email))
            {
                return OperationResult.Fail(l["Choose Immediately, Daily digest or Never."]);
            }
        }

        await db.InTransactionAsync(
            async ct =>
            {
                foreach (var (type, email) in choices)
                {
                    if (email == NotificationTypes.DefaultEmail(type))
                    {
                        await db.NotificationPreferences.Where(p => p.UserId == userId && p.Type == type).ExecuteDeleteAsync(ct);
                        continue;
                    }

                    // One atomic statement, so two saves at once cannot collide on the key.
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        MERGE [NotificationPreferences] WITH (HOLDLOCK) AS t
                        USING (SELECT {userId} AS [UserId], {type} AS [Type]) AS s
                        ON t.[UserId] = s.[UserId] AND t.[Type] = s.[Type]
                        WHEN MATCHED THEN UPDATE SET [Email] = {(int)email}
                        WHEN NOT MATCHED THEN INSERT ([UserId], [Type], [Email]) VALUES ({userId}, {type}, {(int)email});
                        """,
                        ct);
                }

                return true;
            },
            cancellationToken);
        return OperationResult.Ok;
    }

    /// <summary>The name of a type of notification, as the preferences list it.</summary>
    public string TypeName(string type) => type switch
    {
        NotificationTypes.Mention => l["Mentions"],
        NotificationTypes.Reply => l["Replies"],
        NotificationTypes.CommentOnYourItem => l["Comments on your guides and pages"],
        NotificationTypes.AccessGranted => l["Access given to you"],
        NotificationTypes.OwnershipTransferred => l["Guides and pages given to you"],
        NotificationTypes.ReviewRequested => l["Reviews asked of you"],
        NotificationTypes.ReviewApproved => l["Approvals of your guides and pages"],
        NotificationTypes.ChangesRequested => l["Changes asked for in your guides and pages"],
        _ => type,
    };

    /// <summary>One sentence on when a type of notification happens.</summary>
    public string TypeDescription(string type) => type switch
    {
        NotificationTypes.Mention => l["Someone mentions you in a comment."],
        NotificationTypes.Reply => l["Someone replies in a thread you started or replied in."],
        NotificationTypes.CommentOnYourItem => l["Someone comments on a guide or a page you own."],
        NotificationTypes.AccessGranted => l["Someone gives you access to a guide, a page or a folder."],
        NotificationTypes.OwnershipTransferred => l["Someone makes you the owner of a guide or a page."],
        NotificationTypes.ReviewRequested => l["Someone asks you to review a guide or a page before readers get it."],
        NotificationTypes.ReviewApproved => l["A reviewer approves a guide or a page you sent for review."],
        NotificationTypes.ChangesRequested => l["A reviewer asks for changes to a guide or a page you sent for review."],
        _ => string.Empty,
    };

    /// <summary>
    /// Describes notifications of <paramref name="userId"/> in the current culture: who did what, on which item, with
    /// the comment's text for comments. The item's name, the excerpt and the link are left out when the person can no
    /// longer open the item. A fixed number of queries, whatever the number of notifications.
    /// </summary>
    public async Task<IReadOnlyList<NotificationView>> DescribeAsync(Guid userId, IReadOnlyList<Notification> notifications, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        if (notifications.Count == 0)
        {
            return [];
        }

        var guideIds = IdsOf(notifications, ItemType.Guide);
        var pageIds = IdsOf(notifications, ItemType.Page);
        var folderIds = IdsOf(notifications, ItemType.Folder);
        var guideLevels = guideIds.Count == 0 ? new Dictionary<Guid, GuideLevel>() : await permissions.GetGuideLevelsAsync(userId, guideIds, cancellationToken);
        var folderLevels = folderIds.Count == 0 ? new Dictionary<Guid, AccessLevel>() : await permissions.GetFolderLevelsAsync(userId, folderIds, cancellationToken);
        var openGuides = guideIds.Where(id => guideLevels.TryGetValue(id, out var level) && level.Level >= AccessLevel.View).ToList();
        var openFolders = folderIds.Where(id => folderLevels.GetValueOrDefault(id) >= AccessLevel.View).ToList();
        var titles = openGuides.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Guides.AsNoTracking().Where(g => openGuides.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Title, cancellationToken);
        // ADR 0074: pages, as guides.
        var openPages = new List<Guid>();
        foreach (var id in pageIds)
        {
            if (await permissions.GetLevelAsync(userId, ItemRef.Page(id), cancellationToken) >= AccessLevel.View)
            {
                openPages.Add(id);
            }
        }

        var pageTitles = openPages.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Pages.AsNoTracking().Where(p => openPages.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Title, cancellationToken);
        var folders = openFolders.Count == 0
            ? new Dictionary<Guid, (string Name, string? Slug)>()
            : await (from f in db.Folders.AsNoTracking()
                     join w in db.Workspaces.AsNoTracking() on f.WorkspaceId equals w.Id
                     where openFolders.Contains(f.Id)
                     select new { f.Id, f.Name, w.Slug }).ToDictionaryAsync(f => f.Id, f => (f.Name, (string?)f.Slug), cancellationToken);

        bool CanOpen(Notification n) => n.ItemId is { } id && n.ItemType switch
        {
            ItemType.Guide => titles.ContainsKey(id),
            ItemType.Page => pageTitles.ContainsKey(id),
            ItemType.Folder => folders.ContainsKey(id),
            _ => false,
        };

        var commentIds = notifications.Where(n => n.CommentId is not null && CanOpen(n)).Select(n => n.CommentId!.Value).Distinct().ToList();
        var bodies = commentIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Comments.AsNoTracking()
                .Where(c => commentIds.Contains(c.Id) && c.DeletedUtc == null)
                .ToDictionaryAsync(c => c.Id, c => c.Body, cancellationToken);
        var people = notifications.Where(n => n.ActorUserId is not null).Select(n => n.ActorUserId!.Value)
            .Concat(bodies.Values.SelectMany(body => MarkdownLite.MentionedUserIds(body)))
            .Distinct()
            .ToList();
        var names = await db.Users.AsNoTracking().Where(u => people.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);

        return [.. notifications.Select(n =>
        {
            var open = CanOpen(n);
            string? itemName = null;
            string? url = null;
            if (open && n.ItemType == ItemType.Guide)
            {
                itemName = titles[n.ItemId!.Value];
                url = n.CommentId is { } commentId && IsAboutComment(n.Type)
                    ? $"/guides/{n.ItemId:D}#comment-{commentId:D}"
                    : NotificationTypes.IsAboutReview(n.Type) ? $"/guides/{n.ItemId:D}/edit#review" : $"/guides/{n.ItemId:D}";
            }
            else if (open && n.ItemType == ItemType.Page)
            {
                itemName = pageTitles[n.ItemId!.Value];
                url = n.CommentId is { } commentId && IsAboutComment(n.Type)
                    ? $"/pages/{n.ItemId:D}#comment-{commentId:D}"
                    : NotificationTypes.IsAboutReview(n.Type) ? $"/pages/{n.ItemId:D}/edit#review" : $"/pages/{n.ItemId:D}";
            }
            else if (open && n.ItemType == ItemType.Folder)
            {
                var (name, slug) = folders[n.ItemId!.Value];
                itemName = name;
                url = slug is null ? $"/?folder={n.ItemId:D}" : $"/w/{Uri.EscapeDataString(slug)}?folder={n.ItemId:D}";
            }

            var actorName = n.ActorUserId is { } actor && names.TryGetValue(actor, out var found) ? found : null;
            var excerpt = n.CommentId is { } comment && bodies.TryGetValue(comment, out var body)
                ? MarkdownLite.ToPlainText(body, id => names.TryGetValue(id, out var name) ? name : null, ExcerptLength)
                : null;
            return new NotificationView(
                n.Id,
                n.Type,
                Text(n.Type, actorName, itemName, n.ItemType),
                n.ActorUserId,
                actorName,
                n.ItemType,
                n.ItemId,
                itemName,
                n.CommentId,
                string.IsNullOrEmpty(excerpt) ? null : excerpt,
                url,
                DateTime.SpecifyKind(n.CreatedUtc, DateTimeKind.Utc),
                n.ReadUtc is { } read ? DateTime.SpecifyKind(read, DateTimeKind.Utc) : null);
        })];
    }

    /// <summary>Whether a type is about a comment, so its link opens the comment.</summary>
    public static bool IsAboutComment(string type) =>
        type is NotificationTypes.Mention or NotificationTypes.Reply or NotificationTypes.CommentOnYourItem;

    /// <summary>The sentence for a notification: who did what, on which item.</summary>
    private string Text(string type, string? actorName, string? itemName, ItemType? itemType)
    {
        var actor = actorName ?? l["Someone"].Value;
        var item = itemName is not null
            ? l["“{0}”", itemName].Value
            : itemType switch
            {
                ItemType.Folder => l["a folder you can no longer open"].Value,
                ItemType.Page => l["a page you can no longer open"].Value,
                _ => l["a guide you can no longer open"].Value,
            };
        return type switch
        {
            NotificationTypes.Mention => l["{0} mentioned you in a comment on {1}", actor, item],
            NotificationTypes.Reply => l["{0} replied in a thread on {1}", actor, item],
            NotificationTypes.CommentOnYourItem => l["{0} commented on {1}", actor, item],
            NotificationTypes.AccessGranted => l["{0} gave you access to {1}", actor, item],
            NotificationTypes.OwnershipTransferred => l["{0} made you the owner of {1}", actor, item],
            NotificationTypes.ReviewRequested => l["{0} asked you to review {1}", actor, item],
            NotificationTypes.ReviewApproved => l["{0} approved {1}", actor, item],
            NotificationTypes.ChangesRequested => l["{0} asked for changes to {1}", actor, item],
            _ => item,
        };
    }

    private static List<Guid> IdsOf(IEnumerable<Notification> notifications, ItemType type) =>
        [.. notifications.Where(n => n.ItemType == type && n.ItemId is not null).Select(n => n.ItemId!.Value).Distinct()];
}
