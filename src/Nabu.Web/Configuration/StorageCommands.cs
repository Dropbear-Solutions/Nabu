using Nabu.Infrastructure.Storage;

namespace Nabu.Web.Configuration;

/// <summary>
/// DEP-06 (ADR 0050): <c>dotnet Nabu.Web.dll storage migrate --to AzureBlob</c> copies every stored file from the
/// configured store to the other one. Run it while the server runs (it copies almost everything), stop the server, run
/// it again (it copies what was added meanwhile), set <c>Storage:Provider</c> to the new store and start the server.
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
        var at = Array.IndexOf(args, "--to");
        var target = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        if (target is null)
        {
            await output.WriteLineAsync("Usage: storage migrate --to AzureBlob|LocalDisk");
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
            var result = await migration.CopyAsync(target, progress, CancellationToken.None);
            await output.WriteLineAsync($"Copied {result.Copied} files to {target}; {result.AlreadyThere} were there already; {result.Failed} failed.");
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
}
