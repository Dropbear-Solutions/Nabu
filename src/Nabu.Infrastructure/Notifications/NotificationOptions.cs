using System.ComponentModel.DataAnnotations;

namespace Nabu.Infrastructure.Notifications;

/// <summary>COL-06 and NFR-08 (ADR 0041): notification settings.</summary>
public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";

    /// <summary>The hour (0 to 23), in each person's own time zone, at which their daily digest goes out.</summary>
    [Range(0, 23)]
    public int DigestHour { get; set; } = 8;
}

/// <summary>
/// COL-06: tells the open pages of people whose notifications changed (a new one, or some marked read) so the bell
/// updates. The web app pushes over SignalR; without it nothing happens, and pages poll.
/// </summary>
public interface INotificationNotifier
{
    Task NotificationsChangedAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken);
}

internal sealed class NullNotificationNotifier : INotificationNotifier
{
    public Task NotificationsChangedAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken) => Task.CompletedTask;
}
