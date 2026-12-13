using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Comments;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Webhooks;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;

namespace Nabu.Infrastructure.Webhooks;

/// <summary>Which webhook event a domain event is, and about which guide or (ADR 0074) page.</summary>
public sealed record WebhookEventOf(string Event, Guid ItemId, IReadOnlyList<string>? Changes, ItemType ItemType = ItemType.Guide);

/// <summary>
/// EXT-03 (ADR 0065): the body of a webhook message, version 1, in Standard Webhooks' shape: <c>type</c>,
/// <c>timestamp</c> and <c>data</c>. Data names the workspace, who did it, and the guide (with its address); a
/// <c>guide.updated</c> says what <c>changes</c>, and a <c>comment.added</c> carries the comment as plain text. Like the API
/// (ADR 0064), version 1 only gains fields. Written when the event is delivered, and kept with the delivery so every
/// try sends the same bytes. ADR 0074: pages have the guides' four events (<c>page.created</c>, <c>page.updated</c>,
/// <c>page.published</c>, <c>page.deleted</c>) and their comments a <c>comment.added</c>; their data names the
/// <c>page</c> where a guide's names the <c>guide</c>, in the same shape.
/// </summary>
public sealed class WebhookPayloads(NabuDbContext db, IPublicUrls urls, TimeProvider time)
{
    /// <summary>The fields of <c>changes</c> in a <c>guide.updated</c>.</summary>
    public static class Changes
    {
        public const string Status = "status";
        public const string Folder = "folder";
        public const string Restored = "restored";
        public const string Steps = "steps";

        /// <summary>ADR 0074: a page's blocks, announced once editing is quiet, as a guide's steps are.</summary>
        public const string Blocks = "blocks";
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The webhook event of <paramref name="domainEvent"/>, or null when webhooks do not send it.</summary>
    public static WebhookEventOf? Map(DomainEvent domainEvent) => domainEvent switch
    {
        GuideCreated e => new(WebhookEvents.GuideCreated, e.GuideId, null),
        GuideUpdated e => new(WebhookEvents.GuideUpdated, e.GuideId, e.Fields),
        GuideStatusChanged e => new(WebhookEvents.GuideUpdated, e.GuideId, [Changes.Status]),
        GuideMoved e => new(WebhookEvents.GuideUpdated, e.GuideId, [Changes.Folder]),
        GuideRestored e => new(WebhookEvents.GuideUpdated, e.GuideId, [Changes.Restored]),
        GuideContentChanged e => new(WebhookEvents.GuideUpdated, e.GuideId, [Changes.Steps]),
        GuidePublished e => new(WebhookEvents.GuidePublished, e.GuideId, null),
        GuideDeleted e => new(WebhookEvents.GuideDeleted, e.GuideId, null),
        CommentAdded { ItemType: nameof(ItemType.Guide) } e => new(WebhookEvents.CommentAdded, e.ItemId, null),
        PageCreated e => Page(WebhookEvents.PageCreated, e.PageId),
        PageUpdated e => Page(WebhookEvents.PageUpdated, e.PageId, e.Fields),
        PageStatusChanged e => Page(WebhookEvents.PageUpdated, e.PageId, [Changes.Status]),
        PageMoved e => Page(WebhookEvents.PageUpdated, e.PageId, [Changes.Folder]),
        PageRestored e => Page(WebhookEvents.PageUpdated, e.PageId, [Changes.Restored]),
        PagePublished e => Page(WebhookEvents.PagePublished, e.PageId),
        PageDeleted e => Page(WebhookEvents.PageDeleted, e.PageId),
        CommentAdded { ItemType: nameof(ItemType.Page) } e => Page(WebhookEvents.CommentAdded, e.ItemId),
        _ => null,
    };

    private static WebhookEventOf Page(string webhookEvent, Guid pageId, IReadOnlyList<string>? changes = null) =>
        new(webhookEvent, pageId, changes, ItemType.Page);

    /// <summary>The body for an event, or null when what it is about has gone (a guide deleted for good meanwhile).</summary>
    public async Task<string?> BuildAsync(DeliveredEvent delivered, WebhookEventOf of, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        ArgumentNullException.ThrowIfNull(of);
        var page = of.ItemType == ItemType.Page;
        var row = page
            ? await db.Pages.AsNoTracking()
                .Where(p => p.Id == of.ItemId)
                .Select(p => new { p.Id, p.Title, p.Status, p.FolderId, p.UpdatedUtc, InTrash = p.DeletedUtc != null })
                .SingleOrDefaultAsync(cancellationToken)
            : await db.Guides.AsNoTracking()
                .Where(g => g.Id == of.ItemId)
                .Select(g => new { g.Id, g.Title, g.Status, g.FolderId, g.UpdatedUtc, InTrash = g.DeletedUtc != null })
                .SingleOrDefaultAsync(cancellationToken);
        var path = page ? "/pages/" : "/guides/";
        ItemData item;
        if (row is not null)
        {
            item = new ItemData(row.Id, row.Title, row.Status.ToString(), row.FolderId, urls.Absolute($"{path}{row.Id:D}").ToString(), Utc(row.UpdatedUtc), row.InTrash);
        }
        else if (delivered.Event is GuideDeleted deleted)
        {
            item = new ItemData(deleted.GuideId, deleted.Title, null, null, null, null, true);
        }
        else if (delivered.Event is PageDeleted gone)
        {
            item = new ItemData(gone.PageId, gone.Title, null, null, null, null, true);
        }
        else
        {
            return null;
        }

        CommentData? comment = null;
        if (delivered.Event is CommentAdded added)
        {
            var written = await db.Comments.AsNoTracking()
                .Where(c => c.Id == added.CommentId && c.DeletedUtc == null)
                .Select(c => new { c.Id, c.ThreadId, c.StepId, c.Body, c.CreatedUtc })
                .SingleOrDefaultAsync(cancellationToken);
            if (written is null)
            {
                return null;
            }

            var mentioned = MarkdownLite.MentionedUserIds(written.Body);
            var names = await db.Users.AsNoTracking()
                .Where(u => mentioned.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
            // ADR 0074: a comment on a page may be on one of its blocks, as one on a guide may be on a step.
            comment = new CommentData(
                written.Id,
                written.ThreadId,
                page ? null : written.StepId,
                MarkdownLite.ToPlainText(written.Body, id => names.GetValueOrDefault(id)),
                urls.Absolute($"{path}{of.ItemId:D}#comment-{written.Id:D}").ToString(),
                Utc(written.CreatedUtc))
            {
                BlockId = page ? written.StepId : null,
            };
        }

        var data = new EventData(
            await WorkspaceAsync(delivered.WorkspaceId, cancellationToken),
            await ActorAsync(delivered.ActorUserId, cancellationToken),
            page ? null : item,
            of.Changes,
            comment,
            null)
        {
            Page = page ? item : null,
        };
        return Serialize(of.Event, Utc(delivered.OccurredUtc), data);
    }

    /// <summary>The body of a test message: the workspace, who asked for it, and the webhook.</summary>
    public async Task<string> PingAsync(Guid workspaceId, Guid? actorId, Guid webhookId, string webhookName, CancellationToken cancellationToken)
    {
        var data = new EventData(
            await WorkspaceAsync(workspaceId, cancellationToken),
            await ActorAsync(actorId, cancellationToken),
            null,
            null,
            null,
            new WebhookData(webhookId, webhookName));
        return Serialize(WebhookEvents.Ping, time.GetUtcNow().UtcDateTime, data);
    }

    private static string Serialize(string type, DateTime timestamp, EventData data) =>
        JsonSerializer.Serialize(new Message(type, timestamp, data), Json);

    private async Task<WorkspaceData?> WorkspaceAsync(Guid? workspaceId, CancellationToken cancellationToken) =>
        workspaceId is not { } id
            ? null
            : await db.Workspaces.AsNoTracking()
                .Where(w => w.Id == id)
                .Select(w => new WorkspaceData(w.Id, w.Name, w.Slug))
                .SingleOrDefaultAsync(cancellationToken);

    private async Task<ActorData?> ActorAsync(Guid? userId, CancellationToken cancellationToken) =>
        userId is not { } id
            ? null
            : await db.Users.AsNoTracking()
                .Where(u => u.Id == id)
                .Select(u => new ActorData(u.Id, u.DisplayName))
                .SingleOrDefaultAsync(cancellationToken);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private sealed record Message(string Type, DateTime Timestamp, EventData Data);

    private sealed record EventData(
        WorkspaceData? Workspace,
        ActorData? Actor,
        ItemData? Guide,
        IReadOnlyList<string>? Changes,
        CommentData? Comment,
        WebhookData? Webhook)
    {
        /// <summary>ADR 0074: the page an event is about, in the shape of <see cref="Guide"/>.</summary>
        public ItemData? Page { get; init; }
    }

    private sealed record WorkspaceData(Guid Id, string Name, string? Slug);

    private sealed record ActorData(Guid Id, string Name);

    private sealed record ItemData(Guid Id, string Title, string? Status, Guid? FolderId, string? Url, DateTime? UpdatedUtc, bool InTrash);

    private sealed record CommentData(Guid Id, Guid? ThreadId, Guid? StepId, string Text, string Url, DateTime CreatedUtc)
    {
        /// <summary>ADR 0074: the block of a page a comment is on.</summary>
        public Guid? BlockId { get; init; }
    }

    private sealed record WebhookData(Guid Id, string Name);
}
