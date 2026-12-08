using Microsoft.AspNetCore.Authorization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Recordings;
using Nabu.Web.Accounts;

namespace Nabu.Web.Recordings;

/// <summary>
/// CAP-08: only the person who made the recording in the <c>{recordingId}</c> route value, while they may still record
/// in its workspace. Anyone else gets 404, so recording ids cannot be probed.
/// </summary>
public sealed class RecordingOwnerRequirement : IAuthorizationRequirement
{
    public const string RouteValue = "recordingId";
}

internal sealed record RecordingFeature(Recording? Recording);

internal sealed class RecordingOwnerHandler(RecordingService recordings, Workspaces.CurrentWorkspace current) : AuthorizationHandler<RecordingOwnerRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, RecordingOwnerRequirement requirement)
    {
        if (context.Resource is not HttpContext http || context.User.FindUserId() is not { } userId)
        {
            return;
        }

        var feature = http.Features.Get<RecordingFeature>();
        if (feature is null)
        {
            var value = http.GetRouteValue(RecordingOwnerRequirement.RouteValue)?.ToString();
            feature = new RecordingFeature(Guid.TryParse(value, out var id) ? await recordings.FindAsync(id, userId, http.RequestAborted) : null);
            http.Features.Set(feature);
        }

        if (feature.Recording is { } recording && recording.UserId == userId)
        {
            // SEC-03 (ADR 0036): the recording's workspace may require two-factor sign-in first.
            if (await current.MustSetUpTwoFactorAsync(recording.WorkspaceId, http.RequestAborted))
            {
                TwoFactorRequirement.Fail(context, this);
                return;
            }

            context.Succeed(requirement);
        }
    }
}

internal static class RecordingHttpContextExtensions
{
    /// <summary>The recording this request was authorised for. Only valid on endpoints that require the recording policy.</summary>
    public static Recording GetRecording(this HttpContext context) =>
        context.Features.Get<RecordingFeature>()?.Recording
        ?? throw new InvalidOperationException("This endpoint does not require the recording policy.");
}
