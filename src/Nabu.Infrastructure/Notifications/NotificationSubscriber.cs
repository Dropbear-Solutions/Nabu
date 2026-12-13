using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Jobs;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Notifications;

/// <summary>
/// COL-06 (ADR 0041): turns delivered events into notifications.
/// <list type="bullet">
/// <item><c>comment.added</c>: the people it mentions (Mention), the people in its thread (Reply) and the item's owner
/// (CommentOnYourItem), each once, as the most specific.</item>
/// <item><c>comment.edited</c>: the people it newly mentions (Mention).</item>
/// <item><c>access.granted</c>: a person given access they did not have (AccessGranted). Teams are not told.</item>
/// <item><c>item.ownership_transferred</c>: the new owner (OwnershipTransferred, COL-05).</item>
/// <item><c>guide.review_requested</c>: the reviewers named (ReviewRequested, COL-04).</item>
/// <item><c>guide.review_decided</c>: the person who asked for the review (ReviewApproved or ChangesRequested).</item>
/// </list>
/// ADR 0074: the same for pages (comments, access, ownership, <c>page.review_requested</c> and
/// <c>page.review_decided</c>).
/// Nobody is told about what they did themselves, and only people are told: never a deactivated account, an API key's
/// service account, or someone who cannot open the item at that moment. A delivery repeated after a failure makes no
/// second notification (one per event, person and type, kept by a unique index). When the person wants a type by
/// email at once, the email is queued with the notification, in the same transaction.
/// </summary>
internal sealed partial class NotificationSubscriber(
    NabuDbContext db,
    IPermissionService permissions,
    IJobQueue jobs,
    INotificationNotifier notifier,
    ILogger<NotificationSubscriber> logger) : IOutboxSubscriber
{
    private const int Attempts = 3;

    public async Task HandleAsync(DeliveredEvent delivered, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var told = await NotifyAsync(delivered, cancellationToken);
                if (told.Count > 0)
                {
                    LogCreated(logger, told.Count, delivered.Type, delivered.MessageId);
                    await notifier.NotificationsChangedAsync(told, cancellationToken);
                }

                return;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } && attempt < Attempts)
            {
                // Delivered twice at the same moment: the other delivery wrote some of them. Look again.
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>Writes the event's notifications that do not exist yet; returns who was told.</summary>
    private async Task<IReadOnlyCollection<Guid>> NotifyAsync(DeliveredEvent delivered, CancellationToken cancellationToken)
    {
        if (await PlanAsync(delivered, cancellationToken) is not { Recipients.Count: > 0 } plan)
        {
            return [];
        }

        var ids = plan.Recipients.Keys.ToList();
        var people = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id) && u.DeactivatedUtc == null && !u.IsServiceAccount)
            .Select(u => new { u.Id, CanBeEmailed = u.EmailConfirmed && u.Email != null })
            .ToListAsync(cancellationToken);
        var existing = await db.Notifications.AsNoTracking()
            .Where(n => n.SourceEventId == delivered.MessageId)
            .Select(n => new { n.UserId, n.Type })
            .ToListAsync(cancellationToken);
        var choices = await db.NotificationPreferences.AsNoTracking()
            .Where(p => ids.Contains(p.UserId))
            .ToListAsync(cancellationToken);

        var told = new List<Guid>();
        foreach (var person in people)
        {
            var type = plan.Recipients[person.Id];
            if (existing.Any(e => e.UserId == person.Id && e.Type == type)
                || await permissions.GetLevelAsync(person.Id, plan.Item, cancellationToken) < AccessLevel.View)
            {
                continue;
            }

            var notification = new Notification
            {
                UserId = person.Id,
                WorkspaceId = plan.WorkspaceId,
                Type = type,
                ItemType = plan.Item.Type,
                ItemId = plan.Item.Id,
                CommentId = plan.CommentId,
                ActorUserId = plan.ActorId,
                SourceEventId = delivered.MessageId,
                CreatedUtc = delivered.OccurredUtc,
            };
            db.Notifications.Add(notification);
            var email = choices.FirstOrDefault(c => c.UserId == person.Id && c.Type == type)?.Email ?? NotificationTypes.DefaultEmail(type);
            if (email == NotificationEmail.Immediately && person.CanBeEmailed)
            {
                jobs.Enqueue(new NotificationEmailJob(notification.Id));
            }

            told.Add(person.Id);
        }

        if (told.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        return told;
    }

    /// <summary>Who may be told about the event, as which type, and what about; null for events nobody is told about.</summary>
    private async Task<Plan?> PlanAsync(DeliveredEvent delivered, CancellationToken cancellationToken)
    {
        var actor = delivered.ActorUserId ?? delivered.Event.ActorUserId;
        switch (delivered.Event)
        {
            case CommentAdded added when Item(added.ItemType, added.ItemId) is { } item:
            {
                if (await PlaceAsync(item, cancellationToken) is not { } place)
                {
                    return null;
                }

                var thread = added.ThreadId is { } threadId
                    ? await db.Comments.AsNoTracking()
                        .Where(c => (c.Id == threadId || c.ThreadId == threadId) && c.Id != added.CommentId && c.DeletedUtc == null)
                        .Select(c => c.AuthorId)
                        .Distinct()
                        .ToListAsync(cancellationToken)
                    : [];
                var recipients = NotificationRules.ForNewComment(added.AuthorId, added.MentionedUserIds ?? [], thread, place.OwnerId);
                return new Plan(item, place.WorkspaceId, added.CommentId, actor ?? added.AuthorId, Without(recipients, actor));
            }

            case CommentEdited edited when Item(edited.ItemType, edited.ItemId) is { } item:
            {
                if (await PlaceAsync(item, cancellationToken) is not { } place)
                {
                    return null;
                }

                var recipients = NotificationRules.Pick((edited.NewlyMentionedUserIds ?? []).Select(id => (id, NotificationTypes.Mention)), actor);
                return new Plan(item, place.WorkspaceId, edited.CommentId, actor, recipients);
            }

            // USR-06: new access for a person (not a change of level, and not a team: a team's members are not told).
            case AccessGranted { PrincipalType: nameof(PrincipalType.User), PreviousLevel: null } granted when Item(granted.ItemType, granted.ItemId) is { } item:
            {
                return await PlaceAsync(item, cancellationToken) is { } place
                    ? new Plan(item, place.WorkspaceId, null, actor, NotificationRules.Pick([(granted.PrincipalId, NotificationTypes.AccessGranted)], actor))
                    : null;
            }

            // COL-05.
            case OwnershipTransferred transferred when Item(transferred.ItemType, transferred.ItemId) is { } item:
            {
                return await PlaceAsync(item, cancellationToken) is { } place
                    ? new Plan(item, place.WorkspaceId, null, actor, NotificationRules.Pick([(transferred.NewOwnerId, NotificationTypes.OwnershipTransferred)], actor))
                    : null;
            }

            // COL-04 (ADR 0058): the reviewers named, and the person who asked, about each decision.
            case GuideReviewRequested requested:
            {
                var item = ItemRef.Guide(requested.GuideId);
                return await PlaceAsync(item, cancellationToken) is { } place
                    ? new Plan(item, place.WorkspaceId, null, actor, NotificationRules.Pick(requested.ReviewerIds.Select(id => (id, NotificationTypes.ReviewRequested)), actor))
                    : null;
            }

            case GuideReviewDecided { RequestedById: { } requester } decided:
                return await DecidedAsync(ItemRef.Guide(decided.GuideId), decided.Decision, requester, actor, cancellationToken);

            // ADR 0074: reviews of pages, alike.
            case PageReviewRequested requested:
            {
                var item = ItemRef.Page(requested.PageId);
                return await PlaceAsync(item, cancellationToken) is { } place
                    ? new Plan(item, place.WorkspaceId, null, actor, NotificationRules.Pick(requested.ReviewerIds.Select(id => (id, NotificationTypes.ReviewRequested)), actor))
                    : null;
            }

            case PageReviewDecided { RequestedById: { } requester } decided:
                return await DecidedAsync(ItemRef.Page(decided.PageId), decided.Decision, requester, actor, cancellationToken);

            default:
                return null;
        }
    }

    /// <summary>COL-04: the person who asked for a review, about a decision on it.</summary>
    private async Task<Plan?> DecidedAsync(ItemRef item, string decision, Guid requester, Guid? actor, CancellationToken cancellationToken)
    {
        var type = decision == nameof(Core.Guides.ReviewDecision.Approved) ? NotificationTypes.ReviewApproved : NotificationTypes.ChangesRequested;
        return await PlaceAsync(item, cancellationToken) is { } place
            ? new Plan(item, place.WorkspaceId, null, actor, NotificationRules.Pick([(requester, type)], actor))
            : null;
    }

    /// <summary>The item an event names, for the kinds of item notifications are about (ADR 0074: pages too).</summary>
    private static ItemRef? Item(string type, Guid id) =>
        Enum.TryParse<ItemType>(type, ignoreCase: false, out var itemType) && itemType is ItemType.Guide or ItemType.Page or ItemType.Folder ? new ItemRef(itemType, id) : null;

    /// <summary>The item's workspace (and a guide's or page's owner), or null when it no longer exists.</summary>
    private Task<Place?> PlaceAsync(ItemRef item, CancellationToken cancellationToken) => item.Type switch
    {
        ItemType.Guide => db.Guides.AsNoTracking().Where(g => g.Id == item.Id).Select(g => new Place(g.WorkspaceId, (Guid?)g.OwnerId)).SingleOrDefaultAsync(cancellationToken),
        ItemType.Page => db.Pages.AsNoTracking().Where(p => p.Id == item.Id).Select(p => new Place(p.WorkspaceId, (Guid?)p.OwnerId)).SingleOrDefaultAsync(cancellationToken),
        _ => db.Folders.AsNoTracking().Where(f => f.Id == item.Id).Select(f => new Place(f.WorkspaceId, null)).SingleOrDefaultAsync(cancellationToken),
    };

    private static Dictionary<Guid, string> Without(IReadOnlyDictionary<Guid, string> recipients, Guid? actor) =>
        recipients.Where(r => r.Key != actor).ToDictionary(r => r.Key, r => r.Value);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Count} notifications made from event {MessageId} ({Type})")]
    private static partial void LogCreated(ILogger logger, int count, string type, Guid messageId);

    private sealed record Place(Guid WorkspaceId, Guid? OwnerId);

    private sealed record Plan(ItemRef Item, Guid WorkspaceId, Guid? CommentId, Guid? ActorId, IReadOnlyDictionary<Guid, string> Recipients);
}
