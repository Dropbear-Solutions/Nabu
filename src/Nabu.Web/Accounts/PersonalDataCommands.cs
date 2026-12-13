using Microsoft.AspNetCore.Identity;
using Nabu.Core.Events;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>
/// ADM-09 (ADR 0044): the server operator's tools for people's data, for requests that come to the organisation
/// rather than through Nabu: <c>dotnet Nabu.Web.dll user export someone@example.com data.zip</c> writes the person's
/// data to a file, as the zip they download themselves (ADR 0075; without a file, to the standard output), and
/// <c>dotnet Nabu.Web.dll user erase someone@example.com --yes</c> erases it. Erasure refuses while the person still
/// owns guides (deactivating them in each workspace hands those on).
/// </summary>
public static class PersonalDataCommands
{
    public const int Done = 0;
    public const int NotFound = 1;
    public const int Usage = 2;
    public const int Refused = 3;

    /// <summary>
    /// Writes the person's zip to <paramref name="file"/>, or to <paramref name="output"/> without one. A file is the
    /// safer choice where the shell turns a program's output into text (Windows PowerShell 5.1 does).
    /// </summary>
    public static async Task<int> ExportAsync(IServiceProvider services, string? email, string? file, Stream output, TextWriter messages)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(messages);
        if (string.IsNullOrWhiteSpace(email))
        {
            await messages.WriteLineAsync("Usage: user export <email address> [<file>]");
            await messages.WriteLineAsync("Without a file, the zip is written to the standard output.");
            return Usage;
        }

        var path = string.IsNullOrWhiteSpace(file) ? null : Path.GetFullPath(file);
        if (path is not null && File.Exists(path))
        {
            await messages.WriteLineAsync($"{path} already exists. Choose another file.");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        if (await scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>().FindByEmailAsync(email.Trim()) is not { } user)
        {
            await messages.WriteLineAsync($"No account has the email address {email.Trim()}.");
            return NotFound;
        }

        var personalData = scope.ServiceProvider.GetRequiredService<PersonalDataService>();
        if (path is null)
        {
            await personalData.ExportAsync(user.Id, output, actorUserId: null, UserDataExported.ByOperator, workspaceId: null, CancellationToken.None);
            return Done;
        }

        // Written next to the file, then moved into place, so a failed export never leaves half a file under its name.
        var partial = path + ".partial";
        try
        {
            await using (var stream = new FileStream(partial, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                await personalData.ExportAsync(user.Id, stream, actorUserId: null, UserDataExported.ByOperator, workspaceId: null, CancellationToken.None);
            }

            File.Move(partial, path);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }

        await messages.WriteLineAsync($"The data of {email.Trim()} is in {path}.");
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
