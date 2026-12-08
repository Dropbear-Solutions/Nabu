using Microsoft.EntityFrameworkCore;
using Nabu.Core.Events;
using Nabu.Infrastructure.Data;
using OpenIddict.Abstractions;

namespace Nabu.Web.Accounts;

/// <summary>
/// NFR-09 (ADR 0073, ASVS 7.4.5): the server operator ends sign-ins. <c>dotnet Nabu.Web.dll user sign-out
/// someone@example.com</c> signs one account out of every browser and its browser extensions;
/// <c>user sign-out --all --yes</c> signs everyone out, for example after a suspected breach. Sessions are deleted (each
/// browser is signed out at its next request), a new security stamp keeps any copy of an old sign-in out, and the
/// extensions' authorizations and tokens are revoked. Personal access tokens and API keys are not touched. Each account
/// signed out is recorded in the audit log, with no actor: the operator did it. (Workspace admins end someone's
/// sign-ins by deactivating them, USR-08.)
/// </summary>
public static class SignOutCommand
{
    public const int Done = 0;
    public const int NotFound = 1;
    public const int Usage = 2;

    public static async Task<int> RunAsync(IServiceProvider services, IReadOnlyList<string> arguments, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(output);
        var all = arguments.Contains("--all");
        var email = arguments.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (all == (email is not null) || (all && !arguments.Contains("--yes")))
        {
            await output.WriteLineAsync("Usage: user sign-out <email address>, or user sign-out --all --yes to sign everyone out");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var people = db.Users.AsNoTracking();
        if (!all)
        {
            var normalized = email!.Trim().ToUpperInvariant();
            people = people.Where(u => u.NormalizedEmail == normalized);
        }

        var userIds = await people.Select(u => u.Id).ToListAsync();
        if (userIds.Count == 0)
        {
            await output.WriteLineAsync($"No account has the email address {email!.Trim()}.");
            return NotFound;
        }

        var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        var events = scope.ServiceProvider.GetRequiredService<IDomainEvents>();
        foreach (var userId in userIds)
        {
            await db.Users.Where(u => u.Id == userId)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(u => u.SecurityStamp, Guid.NewGuid().ToString())
                    .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()));
            await db.UserSessions.Where(s => s.UserId == userId).ExecuteDeleteAsync();
            await authorizations.RevokeBySubjectAsync(userId.ToString(), CancellationToken.None);
            await tokens.RevokeBySubjectAsync(userId.ToString(), CancellationToken.None);
            await events.PublishAsync(new UserSignedOut(userId), CancellationToken.None);
        }

        await output.WriteLineAsync(all
            ? $"Signed out {(userIds.Count == 1 ? "1 account" : $"{userIds.Count} accounts")} from every browser and browser extension. Everyone signs in again."
            : $"{email!.Trim()} is signed out of every browser and browser extension.");
        return Done;
    }
}
