using Microsoft.AspNetCore.Identity;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>
/// SEC-03 (ADR 0036): <c>dotnet Nabu.Web.dll user reset-2fa someone@example.com</c>, the way back for someone who has
/// lost both their authenticator app and their recovery codes. Owners and admins cannot remove anyone's second factor
/// from the web, so someone who has taken over an admin account cannot use it to sign in as another person with a
/// stolen password alone; the server's operator can, and the audit log records it.
/// </summary>
public static class TwoFactorReset
{
    public const int Done = 0;
    public const int NotFound = 1;
    public const int Usage = 2;

    public static async Task<int> RunAsync(IServiceProvider services, string? email, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(output);
        if (string.IsNullOrWhiteSpace(email))
        {
            await output.WriteLineAsync("Usage: user reset-2fa <email address>");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        if (await users.FindByEmailAsync(email.Trim()) is not { } user)
        {
            await output.WriteLineAsync($"No account has the email address {email.Trim()}.");
            return NotFound;
        }

        var wasOn = await users.GetTwoFactorEnabledAsync(user);
        await scope.ServiceProvider.GetRequiredService<TwoFactorService>().ResetAsync(user);
        await output.WriteLineAsync(wasOn
            ? $"Two-factor sign-in is off for {user.Email}, and they are signed out everywhere. They sign in with their password and set it up again."
            : $"Two-factor sign-in was not on for {user.Email}; any set-up in progress was cleared.");
        return Done;
    }
}
