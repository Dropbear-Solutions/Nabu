using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Comments;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Comments;

/// <summary>A person as comments show them.</summary>
public sealed record CommentPerson(Guid Id, string DisplayName);

/// <summary>
/// One comment as the reader sees it: sanitised HTML, and its Markdown-lite source only for its author (to edit it).
/// A deleted comment that starts a thread with replies is kept as "deleted", without its text.
/// </summary>
public sealed record CommentView(
    Guid Id,
    Guid? ThreadId,
    Guid? StepId,
    CommentPerson Author,
    string Html,
    string? Source,
    DateTime CreatedUtc,
    DateTime? EditedUtc,
    bool Deleted,
    bool CanEdit,
    bool CanDelete);

/// <summary>A thread: the comment that started it, its replies (oldest first), and whether it is resolved.</summary>
public sealed record CommentThread(CommentView First, IReadOnlyList<CommentView> Replies, DateTime? ResolvedUtc, CommentPerson? ResolvedBy);

/// <summary>The threads on an item, and what the reader may do.</summary>
public sealed record CommentList(IReadOnlyList<CommentThread> Threads, int OpenCount, int ResolvedCount, bool CanComment);

/// <summary>COL-02: someone the comment box offers to mention; <see cref="CanSee"/> false gets a warning (C9).</summary>
public sealed record MentionCandidate(Guid UserId, string DisplayName, string Email, bool CanSee);

/// <summary>Which threads a list shows.</summary>
public enum CommentStatusFilter
{
    Open,
    Resolved,
    All,
}

public enum CommentOutcome
{
    Done,
    NotFound,
    Forbidden,
    Invalid,
}

/// <param name="CannotSee">COL-02: members the comment mentions who cannot see the item, so were not notified.</param>
public sealed record CommentResult(CommentOutcome Outcome, string? Error = null, CommentView? Comment = null, IReadOnlyList<CommentPerson>? CannotSee = null)
{
    public bool Succeeded => Outcome == CommentOutcome.Done;
}

/// <summary>
/// COL-01 to COL-03 (ADR 0040): comments on a guide and its steps. The caller has checked that the person can see the
/// guide (<see cref="GuideAccess"/>); adding, replying and resolving need the Comment level, editing is for the
/// author, and deleting for the author or someone who manages the guide. Mentions (COL-02) name active members of the
/// workspace: someone who can see the guide is notified (through <see cref="CommentAdded"/>); a member who cannot is
/// named back to the author, because a mention never gives access; a guest who cannot see it, a non-member or an API
/// key is not a mention at all, and stays as plain text. ADR 0074: pages and their blocks are commented on by the same
/// code (<see cref="IItemAccess"/>); a page's block takes the place of a guide's step.
/// </summary>
public sealed partial class CommentService(
    NabuDbContext db,
    IPermissionService permissions,
    CommentHtml html,
    IDomainEvents events,
    TimeProvider time,
    IStringLocalizer l)
{
    /// <summary>The most comments one item shows; older threads beyond it are left out.</summary>
    public const int MaxComments = 2000;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<CommentList> ListAsync(IItemAccess access, CommentStatusFilter status, Guid? stepId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var item = access.Item;
        var rows = await db.Comments.AsNoTracking()
            .Where(c => c.ItemType == item.Type && c.ItemId == item.Id)
            .OrderBy(c => c.CreatedUtc)
            .Take(MaxComments)
            .ToListAsync(cancellationToken);

        var replies = rows.Where(c => c.ThreadId is not null && c.DeletedUtc is null).ToLookup(c => c.ThreadId!.Value);
        var threads = rows
            .Where(c => c.ThreadId is null && (c.DeletedUtc is null || replies[c.Id].Any()))
            .ToList();
        var openCount = threads.Count(t => t.ResolvedUtc is null);
        var resolvedCount = threads.Count - openCount;
        var shown = threads
            .Where(t => status == CommentStatusFilter.All || (status == CommentStatusFilter.Open) == (t.ResolvedUtc is null))
            .Where(t => stepId is null || t.StepId == stepId)
            .ToList();

        var visible = shown.Concat(shown.SelectMany(t => replies[t.Id])).ToList();
        var names = await NamesAsync(
            visible.Select(c => c.AuthorId)
                .Concat(visible.SelectMany(c => MarkdownLite.MentionedUserIds(c.Body)))
                .Concat(shown.Where(t => t.ResolvedById is not null).Select(t => t.ResolvedById!.Value)),
            cancellationToken);

        return new CommentList(
            [.. shown.Select(t => new CommentThread(
                View(t, access, names),
                [.. replies[t.Id].Select(r => View(r, access, names))],
                t.ResolvedUtc,
                t.ResolvedById is { } by ? Person(by, names) : null))],
            openCount,
            resolvedCount,
            access.CanComment);
    }

    /// <summary>
    /// Starts a thread on the guide or one of its steps (a page or one of its blocks), or replies in a thread (which
    /// reopens it if it was resolved).
    /// </summary>
    public async Task<CommentResult> AddAsync(IItemAccess access, string? body, Guid? stepId, Guid? threadId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanComment)
        {
            return new(CommentOutcome.Forbidden, ReadOnly(access));
        }

        var item = access.Item;

        if (Validate(body) is { } invalid)
        {
            return invalid;
        }

        Comment? thread = null;
        if (threadId is { } id)
        {
            thread = await db.Comments.SingleOrDefaultAsync(c => c.Id == id && c.ThreadId == null && c.ItemType == item.Type && c.ItemId == item.Id, cancellationToken);
            if (thread is null)
            {
                return new(CommentOutcome.NotFound);
            }

            stepId = thread.StepId;
        }
        else if (stepId is { } step && !(item.Type == ItemType.Page
            ? await db.PageBlocks.AnyAsync(b => b.Id == step && b.PageId == item.Id, cancellationToken)
            : await db.Steps.AnyAsync(s => s.Id == step && s.GuideId == item.Id, cancellationToken)))
        {
            return new(CommentOutcome.NotFound);
        }

        var mentions = await ResolveMentionsAsync(access, body!, cancellationToken);
        var comment = new Comment
        {
            WorkspaceId = access.WorkspaceId,
            ItemType = item.Type,
            ItemId = item.Id,
            StepId = stepId,
            ThreadId = thread?.Id,
            AuthorId = access.UserId,
            Body = mentions.Body,
            CreatedUtc = Now,
        };
        await db.InTransactionAsync(async ct =>
        {
            db.Comments.Add(comment);
            db.CommentMentions.AddRange(mentions.Members.Select(m => new CommentMention { CommentId = comment.Id, UserId = m.Id }));
            events.Raise(new CommentAdded(comment.Id, item.Type.ToString(), item.Id, stepId, thread?.Id, access.UserId, mentions.Notified)
            {
                WorkspaceId = access.WorkspaceId,
                ActorUserId = access.UserId,
            });
            if (thread is { ResolvedUtc: not null })
            {
                thread.ResolvedUtc = null;
                thread.ResolvedById = null;
                events.Raise(new CommentThreadReopened(thread.Id, item.Type.ToString(), item.Id) { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId });
            }

            return await db.SaveChangesAsync(ct);
        }, cancellationToken);

        var names = await NamesAsync([access.UserId, .. MarkdownLite.MentionedUserIds(comment.Body)], cancellationToken);
        return new(CommentOutcome.Done, Comment: View(comment, access, names), CannotSee: mentions.CannotSee);
    }

    /// <summary>The author changes their comment; people it now mentions for the first time are notified.</summary>
    public async Task<CommentResult> EditAsync(IItemAccess access, Guid commentId, string? body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var comment = await FindAsync(access, commentId, cancellationToken);
        if (comment is null)
        {
            return new(CommentOutcome.NotFound);
        }

        if (comment.AuthorId != access.UserId || !access.CanComment)
        {
            return new(CommentOutcome.Forbidden, l["Only the person who wrote a comment can change it."]);
        }

        if (Validate(body) is { } invalid)
        {
            return invalid;
        }

        var mentions = await ResolveMentionsAsync(access, body!, cancellationToken);
        var before = await db.CommentMentions.Where(m => m.CommentId == comment.Id).Select(m => m.UserId).ToListAsync(cancellationToken);
        var newlyNotified = mentions.Notified.Where(id => !before.Contains(id)).ToList();
        if (string.Equals(comment.Body, mentions.Body, StringComparison.Ordinal))
        {
            return new(CommentOutcome.Done, Comment: View(comment, access, await NamesAsync([comment.AuthorId, .. MarkdownLite.MentionedUserIds(comment.Body)], cancellationToken)), CannotSee: mentions.CannotSee);
        }

        await db.InTransactionAsync(async ct =>
        {
            comment.Body = mentions.Body;
            comment.EditedUtc = Now;
            var now = mentions.Members.Select(m => m.Id).ToHashSet();
            await db.CommentMentions.Where(m => m.CommentId == comment.Id && !now.Contains(m.UserId)).ExecuteDeleteAsync(ct);
            db.CommentMentions.AddRange(now.Where(id => !before.Contains(id)).Select(id => new CommentMention { CommentId = comment.Id, UserId = id }));
            events.Raise(new CommentEdited(comment.Id, access.Item.Type.ToString(), access.Item.Id, newlyNotified) { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId });
            return await db.SaveChangesAsync(ct);
        }, cancellationToken);

        var names = await NamesAsync([comment.AuthorId, .. MarkdownLite.MentionedUserIds(comment.Body)], cancellationToken);
        return new(CommentOutcome.Done, Comment: View(comment, access, names), CannotSee: mentions.CannotSee);
    }

    /// <summary>The author, or someone who manages the item, deletes a comment. Its text is gone at once; audited.</summary>
    public async Task<CommentResult> DeleteAsync(IItemAccess access, Guid commentId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var comment = await FindAsync(access, commentId, cancellationToken);
        if (comment is null)
        {
            return new(CommentOutcome.NotFound);
        }

        if (comment.AuthorId != access.UserId && !access.CanManage)
        {
            return new(CommentOutcome.Forbidden, access.Item.Type == ItemType.Page
                ? l["Only the person who wrote a comment, or someone who manages the page, can delete it."]
                : l["Only the person who wrote a comment, or someone who manages the guide, can delete it."]);
        }

        await db.InTransactionAsync(async ct =>
        {
            comment.Body = string.Empty;
            comment.DeletedUtc = Now;
            comment.DeletedById = access.UserId;
            await db.CommentMentions.Where(m => m.CommentId == comment.Id).ExecuteDeleteAsync(ct);
            events.Raise(new CommentDeleted(comment.Id, access.Item.Type.ToString(), access.Item.Id, access.Title, comment.AuthorId)
            {
                WorkspaceId = access.WorkspaceId,
                ActorUserId = access.UserId,
            });
            return await db.SaveChangesAsync(ct);
        }, cancellationToken);
        return new(CommentOutcome.Done);
    }

    /// <summary>COL-03: resolves or reopens a thread; anyone who can comment on the item may.</summary>
    public async Task<CommentResult> SetResolvedAsync(IItemAccess access, Guid threadId, bool resolved, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var item = access.Item;
        var thread = await db.Comments.SingleOrDefaultAsync(c => c.Id == threadId && c.ThreadId == null && c.ItemType == item.Type && c.ItemId == item.Id, cancellationToken);
        if (thread is null)
        {
            return new(CommentOutcome.NotFound);
        }

        if (!access.CanComment)
        {
            return new(CommentOutcome.Forbidden, ReadOnly(access));
        }

        if ((thread.ResolvedUtc is not null) == resolved)
        {
            return new(CommentOutcome.Done);
        }

        await db.InTransactionAsync(async ct =>
        {
            thread.ResolvedUtc = resolved ? Now : null;
            thread.ResolvedById = resolved ? access.UserId : null;
            events.Raise(resolved
                ? new CommentThreadResolved(thread.Id, item.Type.ToString(), item.Id) { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId }
                : new CommentThreadReopened(thread.Id, item.Type.ToString(), item.Id) { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId });
            return await db.SaveChangesAsync(ct);
        }, cancellationToken);
        return new(CommentOutcome.Done);
    }

    /// <summary>
    /// COL-02 and C9: people to offer when the author types <c>@</c> and a name: only those who can see the item. A
    /// member who cannot see it is offered only when the author types their whole email address (marked, so the author
    /// is warned that a mention gives no access), so the typeahead never lists who else is in the workspace. Guests are
    /// offered nobody (USR-07: they never see the member list); other workspaces' people and API keys never appear.
    /// </summary>
    public async Task<IReadOnlyList<MentionCandidate>> MentionCandidatesAsync(IItemAccess access, string? query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var text = (query ?? string.Empty).Trim();
        if (!access.CanComment || access.Role == WorkspaceRole.Guest || text.Length is 0 or > 100)
        {
            return [];
        }

        var members = await (from m in db.WorkspaceMembers
                             join u in db.Users on m.UserId equals u.Id
                             where m.WorkspaceId == access.WorkspaceId && u.DeactivatedUtc == null && !u.IsServiceAccount && u.Id != access.UserId
                                   && (u.DisplayName.Contains(text) || u.Email!.StartsWith(text))
                             orderby u.DisplayName
                             select new { u.Id, u.DisplayName, Email = u.Email ?? string.Empty, m.Role })
            .Take(20)
            .ToListAsync(cancellationToken);

        var canSee = new List<MentionCandidate>();
        var cannotSee = new List<MentionCandidate>();
        foreach (var member in members)
        {
            if (await permissions.GetLevelAsync(member.Id, access.Item, cancellationToken) >= AccessLevel.View)
            {
                canSee.Add(new MentionCandidate(member.Id, member.DisplayName, member.Email, true));
            }
            else if (member.Role != WorkspaceRole.Guest && string.Equals(member.Email, text, StringComparison.OrdinalIgnoreCase))
            {
                cannotSee.Add(new MentionCandidate(member.Id, member.DisplayName, member.Email, false));
            }
        }

        return [.. canSee.Take(8), .. cannotSee.Take(5)];
    }

    private CommentResult? Validate(string? body)
    {
        var text = body?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return new(CommentOutcome.Invalid, l["Write something first."]);
        }

        return text.Length > Comment.BodyMaxLength
            ? new(CommentOutcome.Invalid, l["A comment can be at most {0} characters long.", Comment.BodyMaxLength])
            : null;
    }

    private Task<Comment?> FindAsync(IItemAccess access, Guid commentId, CancellationToken cancellationToken)
    {
        var item = access.Item;
        return db.Comments.SingleOrDefaultAsync(c => c.Id == commentId && c.ItemType == item.Type && c.ItemId == item.Id && c.DeletedUtc == null, cancellationToken);
    }

    /// <summary>Why someone who can read the item's comments cannot add any.</summary>
    private string ReadOnly(IItemAccess access) => access.Item.Type == ItemType.Page
        ? l["You can read this page's comments, but not add any."]
        : l["You can read this guide's comments, but not add any."];

    /// <summary>
    /// The text with its mentions checked: a mention of an active member who is not an API key stays a mention (and is
    /// notified if they can see the guide); any other mention token becomes the plain text <c>@Name</c>.
    /// </summary>
    private async Task<(string Body, IReadOnlyList<CommentPerson> Members, IReadOnlyList<Guid> Notified, IReadOnlyList<CommentPerson> CannotSee)> ResolveMentionsAsync(
        IItemAccess access, string body, CancellationToken cancellationToken)
    {
        var text = body.Trim();
        var ids = MarkdownLite.MentionedUserIds(text);
        if (ids.Count == 0)
        {
            return (text, [], [], []);
        }

        var people = await (from m in db.WorkspaceMembers
                            join u in db.Users on m.UserId equals u.Id
                            where m.WorkspaceId == access.WorkspaceId && ids.Contains(u.Id) && u.DeactivatedUtc == null && !u.IsServiceAccount
                            select new { u.Id, u.DisplayName, m.Role })
            .ToListAsync(cancellationToken);

        var members = new List<CommentPerson>();
        var notified = new List<Guid>();
        var cannotSee = new List<CommentPerson>();
        foreach (var person in people)
        {
            var sees = await permissions.GetLevelAsync(person.Id, access.Item, cancellationToken) >= AccessLevel.View;
            if (!sees && person.Role == WorkspaceRole.Guest)
            {
                continue;
            }

            members.Add(new CommentPerson(person.Id, person.DisplayName));
            if (person.Id == access.UserId)
            {
                continue;
            }

            if (sees)
            {
                notified.Add(person.Id);
            }
            else
            {
                cannotSee.Add(new CommentPerson(person.Id, person.DisplayName));
            }
        }

        var valid = members.Select(m => m.Id).ToHashSet();
        var cleaned = MentionToken().Replace(text, match =>
            Guid.TryParse(match.Groups["id"].Value, out var id) && valid.Contains(id) ? match.Value : "@" + match.Groups["name"].Value);
        return (cleaned, members, notified, cannotSee);
    }

    private async Task<Dictionary<Guid, string>> NamesAsync(IEnumerable<Guid> userIds, CancellationToken cancellationToken)
    {
        var ids = userIds.Distinct().ToList();
        return ids.Count == 0
            ? []
            : await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
    }

    private static CommentPerson Person(Guid id, Dictionary<Guid, string> names) =>
        new(id, names.TryGetValue(id, out var name) ? name : "?");

    private CommentView View(Comment comment, IItemAccess access, Dictionary<Guid, string> names)
    {
        var deleted = comment.DeletedUtc is not null;
        var own = comment.AuthorId == access.UserId;
        return new CommentView(
            comment.Id,
            comment.ThreadId,
            comment.StepId,
            Person(comment.AuthorId, names),
            deleted ? string.Empty : html.Render(comment.Body, id => names.TryGetValue(id, out var name) ? name : null),
            own && !deleted ? comment.Body : null,
            comment.CreatedUtc,
            comment.EditedUtc,
            deleted,
            CanEdit: own && !deleted && access.CanComment,
            CanDelete: !deleted && (own || access.CanManage));
    }

    [GeneratedRegex(@"@\[(?<name>[^\]\n]{1,100})\]\(user:(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\)")]
    private static partial Regex MentionToken();
}
