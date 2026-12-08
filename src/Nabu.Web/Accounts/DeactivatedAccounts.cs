using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Nabu.Infrastructure.Data;

namespace Nabu.Web.Accounts;

/// <summary>
/// USR-08 (ADR 0035): the sign-in cookie of a deactivated account stops working on its next request, not at the next
/// security stamp check (every five minutes): pages, the API, media URLs and the SignalR hubs all authenticate with it.
/// It costs one lookup by primary key per request that carries the cookie. Bearer tokens need no such check: their
/// authorization is revoked with the account and checked on every request (SEC-09).
/// </summary>
internal static class DeactivatedAccounts
{
    /// <summary>Puts the deactivation check in front of the cookie's own validation (the security stamp check).</summary>
    public static Func<CookieValidatePrincipalContext, Task> RejectDeactivated(Func<CookieValidatePrincipalContext, Task> next) => async context =>
    {
        if (context.Principal?.FindUserId() is { } userId
            && await context.HttpContext.RequestServices.GetRequiredService<NabuDbContext>().Users
                .AnyAsync(u => u.Id == userId && u.DeactivatedUtc != null, context.HttpContext.RequestAborted))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
            return;
        }

        await next(context);
    };
}
