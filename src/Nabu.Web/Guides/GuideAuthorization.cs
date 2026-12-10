using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Accounts;

namespace Nabu.Web.Guides;

/// <summary>Requires at least <see cref="Minimum"/> on the guide named by the <c>{guideId}</c> route value.</summary>
public sealed class GuidePermissionRequirement(AccessLevel minimum) : IAuthorizationRequirement
{
    public const string RouteValue = "guideId";

    public AccessLevel Minimum { get; } = minimum;
}

/// <summary>The access worked out for this request, shared by the handler and the endpoint.</summary>
internal sealed record GuideAccessFeature(GuideAccess? Access);

/// <summary>
/// SEC-15: the one authorisation handler for every guide endpoint and page. It checks membership of the guide's
/// workspace and the person's level on the guide (<see cref="IPermissionService"/>, ADR 0025) and keeps the
/// result for the endpoint, which then works on the already-loaded guide.
/// </summary>
internal sealed class GuidePermissionHandler(IPermissionService permissions, Workspaces.CurrentWorkspace current) : AuthorizationHandler<GuidePermissionRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, GuidePermissionRequirement requirement)
    {
        if (context.Resource is not HttpContext http || context.User.FindUserId() is not { } userId)
        {
            return;
        }

        var feature = http.Features.Get<GuideAccessFeature>();
        if (feature is null)
        {
            var guideId = http.GetRouteValue(GuidePermissionRequirement.RouteValue)?.ToString();
            feature = new GuideAccessFeature(Guid.TryParse(guideId, out var id) ? await permissions.FindGuideAsync(id, userId, http.RequestAborted) : null);
            http.Features.Set(feature);
        }

        if (feature.Access is { } granted && granted.UserId == userId && granted.Level >= requirement.Minimum)
        {
            // SEC-03 (ADR 0036): the guide's own workspace may require two-factor sign-in first.
            if (await current.MustSetUpTwoFactorAsync(granted.Guide.WorkspaceId, http.RequestAborted))
            {
                TwoFactorRequirement.Fail(context, this);
                return;
            }

            context.Succeed(requirement);
        }
    }
}

/// <summary>
/// Turns a refused guide requirement into 404 when the person cannot see the guide at all (so nobody can tell a
/// guide in another workspace from one that does not exist), or 403 when they can see it but not do this. A refused
/// recording requirement is always 404. Someone who must first set up two-factor sign-in (SEC-03) is sent to do so.
/// Everything else goes to the default handler (401 challenge, or 403).
/// </summary>
internal sealed class GuideAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(authorizeResult);

        // SEC-03 (ADR 0036): someone who must set up two-factor sign-in first is told so, whatever the policy.
        if (TwoFactorRequirement.IsReasonFor(authorizeResult))
        {
            return TwoFactorRequirement.RespondAsync(context);
        }

        if (authorizeResult.Forbidden && policy.Requirements.OfType<GuidePermissionRequirement>().Any())
        {
            // No body: the status code pages produce Problem Details for the API and the friendly page otherwise.
            context.Response.StatusCode = context.Features.Get<GuideAccessFeature>()?.Access is null
                ? StatusCodes.Status404NotFound
                : StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        if (authorizeResult.Forbidden && policy.Requirements.OfType<PagePermissionRequirement>().Any())
        {
            context.Response.StatusCode = context.Features.Get<PageAccessFeature>()?.Access is null
                ? StatusCodes.Status404NotFound
                : StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        if (authorizeResult.Forbidden && policy.Requirements.OfType<Recordings.RecordingOwnerRequirement>().Any())
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        // USR-07 (ADR 0025): to a Guest, what their role does not reach (the library and its search, the member list,
        // the admin pages) does not exist, as for anything else not shared with them.
        if (authorizeResult.Forbidden
            && policy.Requirements.OfType<Workspaces.WorkspaceRoleRequirement>().Any()
            && context.RequestServices.GetService<Workspaces.CurrentWorkspace>()?.Resolved is { Role: Core.Workspaces.WorkspaceRole.Guest })
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        return _default.HandleAsync(next, context, policy, authorizeResult);
    }
}

internal static class GuideAccessHttpContextExtensions
{
    /// <summary>The guide this request was authorised for. Only valid on endpoints that require a guide policy.</summary>
    public static GuideAccess GetGuideAccess(this HttpContext context) =>
        context.Features.Get<GuideAccessFeature>()?.Access
        ?? throw new InvalidOperationException("This endpoint does not require a guide policy.");
}
