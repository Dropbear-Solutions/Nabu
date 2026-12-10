using Nabu.Infrastructure.Storage;

namespace Nabu.Web.Configuration;

/// <summary>
/// DEP-06 (ADR 0050): <c>nabu storage migrate --from LocalDisk --to AzureBlob</c> (or <c>dotnet Nabu.Web.dll storage
/// migrate ...</c>) copies every stored file from the configured store to the other one. <c>--from</c> may be left
/// out; when given it must name the configured store. Run it while the server runs (it copies almost everything), stop
/// the server, run it again (it copies what was added meanwhile), set <c>Storage:Provider</c> to the new store and
/// start the server.
/// </summary>
public static class StorageCommands
{
    public const int Done = 0;
    public const int Usage = 2;
    public const int Incomplete = 3;

    public static async Task<int> MigrateAsync(IServiceProvider services, string[] args, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        var target = Option(args, "--to");
        var source = Option(args, "--from");
        if (target is null || (source is null && args.Contains("--from")))
        {
            await output.WriteLineAsync("Usage: storage migrate [--from LocalDisk|AzureBlob] --to AzureBlob|LocalDisk");
            await output.WriteLineAsync("--from, when given, must be the store the server uses now (Storage:Provider).");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        var migration = scope.ServiceProvider.GetRequiredService<StorageMigration>();
        var progress = new Progress<int>(count =>
        {
            if (count % 500 == 0)
            {
                output.WriteLine($"{count} files looked at…");
            }
        });
        try
        {
            var result = await migration.CopyAsync(source, target, progress, CancellationToken.None);
            await output.WriteLineAsync($"Copied {result.Copied} files to {target}; {result.AlreadyThere} were there already and the same; {result.Replaced} were there with different contents and were copied again; {result.Failed} failed.");
            if (result.Failed > 0)
            {
                await output.WriteLineAsync("Run the command again to retry those that failed (see the log).");
                return Incomplete;
            }

            await output.WriteLineAsync($"Done. Stop the server, run this again to copy files added meanwhile, then set Storage__Provider={target} and start it.");
            return Done;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await output.WriteLineAsync(ex.Message);
            return Usage;
        }
    }

    /// <summary>The value after <paramref name="name"/>, if there is one that is not another option.</summary>
    private static string? Option(string[] args, string name)
    {
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal) ? args[at + 1] : null;
    }
}
