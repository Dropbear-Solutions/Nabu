using System.Globalization;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): the honey traps for the server's operator, who can let someone back in when nobody who could do it on
/// the web is left: <c>dotnet Nabu.Web.dll honey-traps list</c>, <c>honey-traps unblock &lt;email or IP address&gt;</c> or
/// <c>unblock --all --yes</c>, <c>honey-traps new-token</c>, which makes an API token to plant, and <c>honey-traps test</c>,
/// which sends a test alert and checks Cloudflare's list. The running server follows within seconds. Letting someone back
/// in is recorded in the audit log, with no actor: the operator did it.
/// </summary>
public static class HoneyTrapCommands
{
    public const int Done = 0;
    public const int NotFound = 1;
    public const int Usage = 2;

    /// <summary>The settings are wrong, or Cloudflare refused; the output says why.</summary>
    public const int Failed = 3;

    public static async Task<int> RunAsync(IServiceProvider services, IReadOnlyList<string> arguments, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(output);
        await using var scope = services.CreateAsyncScope();
        try
        {
            return arguments switch
            {
                ["list"] => await ListAsync(scope.ServiceProvider, output),
                ["unblock", "--all", "--yes"] => await UnblockAllAsync(scope.ServiceProvider, output),
                ["unblock", var whom] when !whom.StartsWith('-') => await UnblockAsync(scope.ServiceProvider, whom, output),
                ["new-token"] => await NewTokenAsync(output),
                ["test"] => await TestAsync(scope.ServiceProvider, output),
                _ => await HelpAsync(output),
            };
        }
        catch (OptionsValidationException ex)
        {
            foreach (var failure in ex.Failures)
            {
                await output.WriteLineAsync(failure);
            }

            return Failed;
        }
    }

    private static async Task<int> HelpAsync(TextWriter output)
    {
        await output.WriteLineAsync("Usage: honey-traps list, honey-traps unblock <email or IP address>, honey-traps unblock --all --yes, honey-traps new-token or honey-traps test");
        return Usage;
    }

    private static async Task<int> ListAsync(IServiceProvider services, TextWriter output)
    {
        var blocks = services.GetRequiredService<AccessBlockService>();
        if (!services.GetRequiredService<HoneyTrapRules>().Enabled)
        {
            await output.WriteLineAsync("Honey traps are switched off (HoneyTraps:Enabled), so nobody listed here is refused.");
        }

        var users = await blocks.UsersAsync(CancellationToken.None);
        var addresses = await blocks.AddressesAsync(BlockList.MaxAddresses, CancellationToken.None);
        if (users.Count + addresses.Count == 0)
        {
            await output.WriteLineAsync("Nobody is blocked.");
            return Done;
        }

        foreach (var user in users)
        {
            await output.WriteLineAsync(Line($"{user.Email ?? "API key \"" + user.DisplayName + "\", " + user.UserId}  since {user.CreatedUtc:yyyy-MM-dd HH:mm} UTC  ({user.Trap})"));
        }

        foreach (var address in addresses)
        {
            var until = address.ExpiresUtc is { } expires ? Line($", until {expires:yyyy-MM-dd HH:mm} UTC") : string.Empty;
            var cloudflare = address.CloudflareUtc is null ? string.Empty : ", also at Cloudflare";
            await output.WriteLineAsync(Line($"{address.Network}  since {address.CreatedUtc:yyyy-MM-dd HH:mm} UTC{until}{cloudflare}  ({address.Trap})"));
        }

        await output.WriteLineAsync("Let one back in with \"honey-traps unblock <email or IP address>\", or everyone with \"honey-traps unblock --all --yes\".");
        return Done;
    }

    private static async Task<int> UnblockAsync(IServiceProvider services, string whom, TextWriter output)
    {
        var blocks = services.GetRequiredService<AccessBlockService>();
        if (await blocks.FindAsync(whom, CancellationToken.None) is not { } id || await blocks.UnblockAsync([id], actorId: null, CancellationToken.None) is not [var who])
        {
            await output.WriteLineAsync($"{whom.Trim()} is not blocked. \"honey-traps list\" shows who is.");
            return NotFound;
        }

        await output.WriteLineAsync($"{who} is let back in; the running server follows within seconds.");
        return Done;
    }

    private static async Task<int> UnblockAllAsync(IServiceProvider services, TextWriter output)
    {
        var blocks = services.GetRequiredService<AccessBlockService>();
        var letIn = await blocks.UnblockAsync(await blocks.AllAsync(CancellationToken.None), actorId: null, CancellationToken.None);
        await output.WriteLineAsync(letIn.Count == 0 ? "Nobody is blocked." : Line($"{letIn.Count} let back in; the running server follows within seconds."));
        return Done;
    }

    private static async Task<int> NewTokenAsync(TextWriter output)
    {
        await output.WriteLineAsync(ApiTokenSecret.Create(ApiTokenKind.WorkspaceKey).Token);
        await output.WriteLineAsync("This token never works. Add it to the settings (HoneyTraps__DecoyTokens__Tokens__0), restart Nabu, and leave a copy where");
        await output.WriteLineAsync("only an intruder would find it, such as an old configuration file. Whoever calls the API with it is caught.");
        return Done;
    }

    private static async Task<int> TestAsync(IServiceProvider services, TextWriter output)
    {
        var settings = services.GetRequiredService<IOptions<HoneyTrapOptions>>().Value;
        if (!settings.Enabled)
        {
            await output.WriteLineAsync("Honey traps are switched off: set HoneyTraps__Enabled=true first.");
            return Failed;
        }

        string? cloudflare = null;
        var worked = true;
        if (settings.Cloudflare.Enabled)
        {
            try
            {
                var list = await services.GetRequiredService<CloudflareAddressList>().TestAsync(CancellationToken.None);
                cloudflare = Line($"The Zero Trust list \"{list.Name}\" can be changed; it has {list.Entries} entries, {list.EntriesOfThisServer} of them this server's.")
                    + (list.RefusesIPv6 is { } why ? " It takes no IPv6 networks, so those are blocked by Nabu only. " + why : string.Empty);
            }
            catch (CloudflareException ex)
            {
                cloudflare = ex.Message;
                worked = false;
            }
        }

        await services.GetRequiredService<HoneyTrapAlerts>().SendTestAsync(cloudflare, CancellationToken.None);
        await output.WriteLineAsync("Cloudflare: " + (cloudflare ?? "switched off (HoneyTraps:Cloudflare)."));
        await output.WriteLineAsync($"A test alert to {string.Join(", ", settings.Alerts.Recipients)} is in the queue; the running server sends it in a moment.");
        return worked ? Done : Failed;
    }

    // Operator output is in English with invariant numbers and dates, like the server's log.
    private static string Line(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
