using Microsoft.AspNetCore.Identity;
using Nabu.Core.Events;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>
/// ADM-09 (ADR 0044): the server operator's tools for people's data, for requests that come to the organisation
/// rather than through Nabu: <c>dotnet Nabu.Web.dll user export someone@example.com &gt; data.json</c> writes the
/// person's data to the standard output, and <c>dotnet Nabu.Web.dll user erase someone@example.com --yes</c> erases
/// it. Erasure refuses while the person still owns guides (deactivating them in each workspace hands those on).
/// </summary>
public static class PersonalDataCommands
{
    public const int Done = 0;
    public const int NotFound = 1;
    public const int Usage = 2;
    public const int Refused = 3;

    public static async Task<int> ExportAsync(IServiceProvider services, string? email, Stream output, TextWriter messages)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(messages);
        if (string.IsNullOrWhiteSpace(email))
        {
            await messages.WriteLineAsync("Usage: user export <email address>");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        if (await scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>().FindByEmailAsync(email.Trim()) is not { } user)
        {
            await messages.WriteLineAsync($"No account has the email address {email.Trim()}.");
            return NotFound;
        }

        await scope.ServiceProvider.GetRequiredService<PersonalDataService>().ExportAsync(user.Id, output, CancellationToken.None);
        return Done;
    }

    public static async Task<int> EraseAsync(IServiceProvider services, string? email, bool confirmed, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(output);
        if (string.IsNullOrWhiteSpace(email) || !confirmed)
        {
            await output.WriteLineAsync("Usage: user erase <email address> --yes");
            await output.WriteLineAsync("Erasing cannot be undone: --yes confirms it.");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        if (await scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>().FindByEmailAsync(email.Trim()) is not { } user)
        {
            await output.WriteLineAsync($"No account has the email address {email.Trim()}.");
            return NotFound;
        }

        var result = await scope.ServiceProvider.GetRequiredService<PersonalDataService>().EraseAsync(user.Id, actorUserId: null, UserErased.ByOperator, byWorkspaceOwnerOf: null, CancellationToken.None);
        if (!result.Succeeded)
        {
            await output.WriteLineAsync($"{email.Trim()} cannot be erased yet. {result.Error}");
            return Refused;
        }

        await output.WriteLineAsync($"The data of {email.Trim()} was erased. The account is now {PersonalDataService.ErasedName(user.Id)}.");
        return Done;
    }
}
