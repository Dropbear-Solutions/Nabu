using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Nabu.Infrastructure.Notifications;
using Nabu.Web.Accounts;
using Nabu.Web.Guides;

namespace Nabu.Web.Notifications;

/// <summary>
/// COL-06 (ADR 0041): the bell's live updates. When a person's notifications change (a new one, or some marked read in
/// another tab) every page they have open gets <see cref="NotificationsChanged"/> with their unread count. Clients only
/// listen; a page that cannot connect polls the count instead. Like the other hubs it is not tied to a workspace, and
/// the count covers the workspaces the person is an active member of. The connection closes when the person's sign-in
/// ends (<see cref="LiveConnections"/>).
/// </summary>
[Authorize]
internal sealed class NotificationHub(LiveConnections connections) : NabuHub(connections)
{
    public const string Path = "/hubs/notifications";

    /// <summary>The client method that receives a <see cref="NotificationsChangedMessage"/>.</summary>
    public const string NotificationsChanged = "notificationsChanged";
}

/// <summary>What the bell needs to update itself: how many notifications are unread.</summary>
internal sealed record NotificationsChangedMessage(int Unread);

/// <summary>
/// Pushes each person's new unread count to their open pages. The notifications subscriber and the read endpoints run
/// in scopes of their own, so the count is read in a scope of its own too.
/// </summary>
internal sealed class SignalRNotificationNotifier(
    IHubContext<NotificationHub> hub,
    IServiceScopeFactory scopes,
    ILogger<SignalRNotificationNotifier> logger) : INotificationNotifier
{
    public async Task NotificationsChangedAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();
            foreach (var userId in userIds.Distinct())
            {
                var unread = await notifications.UnreadCountAsync(userId, cancellationToken);
                await hub.Clients.User(NabuUserIdProvider.Format(userId))
                    .SendAsync(NotificationHub.NotificationsChanged, new NotificationsChangedMessage(unread), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The bell is a courtesy: pages poll when they miss a push, so a failed push never fails the change.
            logger.LogWarning(ex, "A change of notifications could not be pushed.");
        }
    }
}
