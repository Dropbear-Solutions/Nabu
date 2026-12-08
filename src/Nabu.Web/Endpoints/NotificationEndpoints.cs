using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Notifications;
using Nabu.Web.Accounts;

namespace Nabu.Web.Endpoints;

/// <summary>
/// COL-06 (ADR 0041): the signed-in person's notifications (the bell and the notifications page use these) and how
/// they are emailed about each type. Notifications are about the person, not a workspace, so any token may call these
/// (<c>AllowAnyApiScope</c>, as <c>/me</c>); a token limited to one workspace sees that workspace's notifications only.
/// Text is in the person's language. Another person's notification answers 404, as one that does not exist
/// (NotificationIdorTests).
/// </summary>
internal static class NotificationEndpoints
{
    public static RouteGroupBuilder MapNotificationEndpoints(this RouteGroupBuilder api)
    {
        var notifications = api.MapGroup("/notifications").WithTags("Notifications").AllowAnyApiScope();
        notifications.MapGet("", ListAsync)
            .WithName("ListNotifications")
            .WithSummary("Your notifications, newest first, a page at a time (page from 1, pageSize up to 50; 20 by default); only the unread ones with unread=true. Items you can no longer open have no name, excerpt or url.");
        notifications.MapGet("/unread-count", CountAsync)
            .WithName("CountUnreadNotifications")
            .WithSummary("How many of your notifications are unread.");
        notifications.MapPost("/{notificationId:guid}/read", ReadAsync)
            .WithName("ReadNotification")
            .WithSummary("Marks one of your notifications read.");
        notifications.MapPost("/read-all", ReadAllAsync)
            .WithName("ReadAllNotifications")
            .WithSummary("Marks all your notifications read.");
        notifications.MapGet("/preferences", GetPreferencesAsync)
            .WithName("GetNotificationPreferences")
            .WithSummary("How you are emailed about each type of notification: Immediately, DailyDigest or Never.");
        notifications.MapPut("/preferences", SetPreferencesAsync)
            .WithName("SetNotificationPreferences")
            .WithSummary("Changes how you are emailed about the types named (others stay as they are): Immediately, DailyDigest or Never.");
        return api;
    }

    private static async Task<Ok<NotificationListResponse>> ListAsync(
        bool? unread,
        int? page,
        int? pageSize,
        ClaimsPrincipal user,
        NotificationService notifications,
        CancellationToken cancellationToken)
    {
        var list = await notifications.ListAsync(user.GetUserId(), unread == true, page ?? 1, pageSize ?? NotificationService.DefaultPageSize, cancellationToken);
        return TypedResults.Ok(new NotificationListResponse([.. list.Items.Select(NotificationResponse.From)], list.Page, list.PageSize, list.HasMore, list.Unread));
    }

    private static async Task<Ok<UnreadCountResponse>> CountAsync(ClaimsPrincipal user, NotificationService notifications, CancellationToken cancellationToken) =>
        TypedResults.Ok(new UnreadCountResponse(await notifications.UnreadCountAsync(user.GetUserId(), cancellationToken)));

    private static async Task<Results<NoContent, NotFound>> ReadAsync(Guid notificationId, ClaimsPrincipal user, NotificationService notifications, CancellationToken cancellationToken) =>
        await notifications.MarkReadAsync(user.GetUserId(), notificationId, cancellationToken) ? TypedResults.NoContent() : TypedResults.NotFound();

    private static async Task<Ok<UnreadCountResponse>> ReadAllAsync(ClaimsPrincipal user, NotificationService notifications, CancellationToken cancellationToken)
    {
        await notifications.MarkAllReadAsync(user.GetUserId(), cancellationToken);
        return TypedResults.Ok(new UnreadCountResponse(await notifications.UnreadCountAsync(user.GetUserId(), cancellationToken)));
    }

    private static async Task<Ok<IReadOnlyList<NotificationPreferenceResponse>>> GetPreferencesAsync(ClaimsPrincipal user, NotificationService notifications, CancellationToken cancellationToken) =>
        TypedResults.Ok(await PreferencesAsync(user.GetUserId(), notifications, cancellationToken));

    private static async Task<Results<Ok<IReadOnlyList<NotificationPreferenceResponse>>, ValidationProblem>> SetPreferencesAsync(
        SetNotificationPreferencesRequest? request,
        ClaimsPrincipal user,
        NotificationService notifications,
        CancellationToken cancellationToken)
    {
        var choices = new Dictionary<string, NotificationEmail>(StringComparer.Ordinal);
        foreach (var choice in request?.Preferences ?? [])
        {
            choices[choice.Type ?? string.Empty] = choice.Email ?? (NotificationEmail)(-1);
        }

        var result = await notifications.SetPreferencesAsync(user.GetUserId(), choices, cancellationToken);
        if (!result.Succeeded)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["preferences"] = [result.Error!] }, title: result.Error);
        }

        return TypedResults.Ok(await PreferencesAsync(user.GetUserId(), notifications, cancellationToken));
    }

    private static async Task<IReadOnlyList<NotificationPreferenceResponse>> PreferencesAsync(Guid userId, NotificationService notifications, CancellationToken cancellationToken) =>
        [.. (await notifications.GetPreferencesAsync(userId, cancellationToken)).Select(p => new NotificationPreferenceResponse(p.Type, p.Name, p.Description, p.Email, p.Default))];
}

/// <summary>
/// A notification. <c>Text</c> is the sentence to show, in the person's language; <c>ItemName</c>, <c>Excerpt</c> (a
/// comment's text, for comments) and <c>Url</c> (relative to the server) are null once the person can no longer open
/// the item. <c>ReadUtc</c> is null while it is unread.
/// </summary>
internal sealed record NotificationResponse(
    Guid Id,
    string Type,
    string Text,
    PersonResponse? Actor,
    ItemType? ItemType,
    Guid? ItemId,
    string? ItemName,
    Guid? CommentId,
    string? Excerpt,
    string? Url,
    DateTime CreatedUtc,
    DateTime? ReadUtc)
{
    public static NotificationResponse From(NotificationView view) => new(
        view.Id,
        view.Type,
        view.Text,
        view.ActorId is { } actor ? new PersonResponse(actor, view.ActorName ?? string.Empty) : null,
        view.ItemType,
        view.ItemId,
        view.ItemName,
        view.CommentId,
        view.Excerpt,
        view.Url,
        view.CreatedUtc,
        view.ReadUtc);
}

internal sealed record NotificationListResponse(IReadOnlyList<NotificationResponse> Items, int Page, int PageSize, bool HasMore, int Unread);

internal sealed record UnreadCountResponse(int Unread);

internal sealed record NotificationPreferenceResponse(string Type, string Name, string Description, NotificationEmail Email, NotificationEmail Default);

internal sealed record NotificationPreferenceChoice(string? Type, NotificationEmail? Email);

internal sealed record SetNotificationPreferencesRequest(IReadOnlyList<NotificationPreferenceChoice>? Preferences);
