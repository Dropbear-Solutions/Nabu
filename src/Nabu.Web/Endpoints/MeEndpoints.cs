using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Accounts;

namespace Nabu.Web.Endpoints;

/// <summary>SEC-09: who the caller is, so the extension can show the account and pick a workspace after signing in.</summary>
internal static class MeEndpoints
{
    public static RouteGroupBuilder MapMeEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/me", GetMeAsync)
            .WithTags("Account")
            .AllowAnyApiScope()
            .WithName("GetMe")
            .WithSummary("Returns the signed-in user and the workspaces they belong to.");
        return api;
    }

    private static async Task<Results<Ok<MeResponse>, UnauthorizedHttpResult>> GetMeAsync(
        ClaimsPrincipal principal,
        UserManager<NabuUser> users,
        WorkspaceService workspaces,
        CancellationToken cancellationToken)
    {
        if (principal.FindUserId() is not { } userId || await users.FindByIdAsync(userId.ToString()) is not { } user)
        {
            return TypedResults.Unauthorized();
        }

        var memberships = await workspaces.GetMembershipsAsync(userId, cancellationToken);
        return TypedResults.Ok(new MeResponse(
            user.Id,
            user.DisplayName,
            user.Email ?? string.Empty,
            [.. memberships.Select(m => new MeWorkspace(m.WorkspaceId, m.WorkspaceName, m.Role.ToString()))])
        {
            ColourMode = user.ColourMode.ToString(),
        });
    }
}

internal sealed record MeResponse(Guid Id, string DisplayName, string Email, IReadOnlyList<MeWorkspace> Workspaces)
{
    /// <summary>
    /// BRD-06 (ADR 0030): <c>System</c>, <c>Light</c> or <c>Dark</c>, as the person chose in the web app, so the browser
    /// extension's side panel looks the same (ADR 0049).
    /// </summary>
    public string ColourMode { get; init; } = nameof(Nabu.Core.Accounts.ColourMode.System);
}

internal sealed record MeWorkspace(Guid Id, string Name, string Role);
