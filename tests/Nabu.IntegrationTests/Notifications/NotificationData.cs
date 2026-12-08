using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Comments;
using Nabu.Core.Events;
using Nabu.Core.Jobs;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Notifications;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Notifications;

/// <summary>
/// COL-06: comments, people and notifications for the notification tests. Comments are written straight into the
/// database with their <c>comment.added</c> event raised through <see cref="IDomainEvents"/>, as the comment service
/// does (COL-01 is built on its own); the outbox then delivers the event when the jobs run.
/// </summary>
public static class NotificationData
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A comment on a guide by <paramref name="authorId"/>, starting a thread or replying in <paramref name="threadId"/>,
    /// mentioning <paramref name="mentioned"/> (their mention tokens are added to the text). Returns its ID.
    /// </summary>
    public static async Task<Guid> CommentAsync(this NabuAppFactory factory, Guid guideId, Guid authorId, string text, Guid? threadId = null, params Guid[] mentioned)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var workspaceId = await db.Guides.Where(g => g.Id == guideId).Select(g => g.WorkspaceId).SingleAsync(Ct);
        var names = await db.Users.Where(u => mentioned.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, Ct);
        var body = string.Join(' ', [text, .. mentioned.Select(id => MarkdownLite.Mention(id, names[id]))]);
        var comment = new Comment
        {
            WorkspaceId = workspaceId,
            ItemType = ItemType.Guide,
            ItemId = guideId,
            ThreadId = threadId,
            AuthorId = authorId,
            Body = body,
            CreatedUtc = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime,
        };
        db.Comments.Add(comment);
        foreach (var id in mentioned)
        {
            db.CommentMentions.Add(new CommentMention { CommentId = comment.Id, UserId = id });
        }

        scope.ServiceProvider.GetRequiredService<IDomainEvents>().Raise(
            new CommentAdded(comment.Id, nameof(ItemType.Guide), guideId, null, threadId, authorId, mentioned) { WorkspaceId = workspaceId, ActorUserId = authorId });
        await db.SaveChangesAsync(Ct);
        return comment.Id;
    }

    /// <summary>Raises <c>comment.edited</c> for a comment that now also mentions <paramref name="newlyMentioned"/>.</summary>
    public static async Task EditCommentAsync(this NabuAppFactory factory, Guid commentId, params Guid[] newlyMentioned)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var comment = await db.Comments.SingleAsync(c => c.Id == commentId, Ct);
        var names = await db.Users.Where(u => newlyMentioned.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, Ct);
        comment.Body = string.Join(' ', [comment.Body, .. newlyMentioned.Select(id => MarkdownLite.Mention(id, names[id]))]);
        comment.EditedUtc = DateTime.UtcNow;
        foreach (var id in newlyMentioned)
        {
            db.CommentMentions.Add(new CommentMention { CommentId = comment.Id, UserId = id });
        }

        scope.ServiceProvider.GetRequiredService<IDomainEvents>().Raise(
            new CommentEdited(comment.Id, nameof(ItemType.Guide), comment.ItemId, newlyMentioned) { WorkspaceId = comment.WorkspaceId, ActorUserId = comment.AuthorId });
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>A person's notifications as stored, oldest first.</summary>
    public static Task<List<Notification>> NotificationsOfAsync(this NabuAppFactory factory, Guid userId) =>
        GuideData.QueryAsync(factory, db => db.Notifications.AsNoTracking().Where(n => n.UserId == userId).OrderBy(n => n.CreatedUtc).ThenBy(n => n.Id).ToListAsync(Ct));

    /// <summary>The notifications made from one event (one comment or one item), whoever they are for.</summary>
    public static Task<List<Notification>> NotificationsAboutAsync(this NabuAppFactory factory, Guid itemId) =>
        GuideData.QueryAsync(factory, db => db.Notifications.AsNoTracking().Where(n => n.ItemId == itemId).OrderBy(n => n.CreatedUtc).ToListAsync(Ct));

    /// <summary>Sets how a person is emailed about a type, as the notifications page does.</summary>
    public static async Task ChooseEmailAsync(this NabuAppFactory factory, Guid userId, string type, NotificationEmail email)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<NotificationService>().SetPreferencesAsync(userId, new Dictionary<string, NotificationEmail> { [type] = email }, Ct))
            .Succeeded.Should().BeTrue();
    }

    /// <summary>One run of the hourly digest task (NFR-08), then the jobs it queued unless <paramref name="runJobs"/> is false.</summary>
    public static async Task RunDigestTaskAsync(this NabuAppFactory factory, bool runJobs = true)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<NotificationDigestTask>().Single().RunAsync(Ct);
        }

        if (runJobs)
        {
            await factory.RunJobsAsync();
        }
    }

    /// <summary>A workspace API key's service account in <paramref name="workspaceId"/>, made by <paramref name="ownerId"/>.</summary>
    public static async Task<Guid> ApiKeyAccountAsync(this NabuAppFactory factory, Guid workspaceId, Guid ownerId, string name, WorkspaceRole role = WorkspaceRole.Editor)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var (outcome, error, key) = await scope.ServiceProvider.GetRequiredService<ApiTokenService>().CreateKeyAsync(workspaceId, ownerId, name, role, ["guides:read"], null, Ct);
        outcome.Should().Be(ApiKeyOutcome.Done, error);
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().ApiTokens.Where(t => t.Id == key!.Id).Select(t => t.UserId).SingleAsync(Ct);
    }

    /// <summary>Changes a person's time zone (USR-01), as the profile page does.</summary>
    public static Task SetTimeZoneAsync(this NabuAppFactory factory, Guid userId, string timeZone) =>
        GuideData.ExecuteAsync(factory, db => db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(set => set.SetProperty(u => u.TimeZone, timeZone), Ct));

    /// <summary>The emails sent so far to <paramref name="address"/> whose subject contains <paramref name="subject"/>.</summary>
    public static List<Core.Email.EmailMessage> EmailsTo(this NabuAppFactory factory, string address, string subject) =>
        [.. factory.Outbox.AllTo(address).Where(m => m.Subject.Contains(subject, StringComparison.Ordinal))];
}
