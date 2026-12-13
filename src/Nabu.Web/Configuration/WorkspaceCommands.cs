using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Security;
using Nabu.Infrastructure.Workspaces;

namespace Nabu.Web.Configuration;

/// <summary>
/// EXP-08 (ADR 0051), for the server's operator:
/// <c>dotnet Nabu.Web.dll workspace export &lt;slug&gt; &lt;file&gt;</c> writes a workspace to a workspace file, and
/// <c>dotnet Nabu.Web.dll workspace import &lt;file&gt; --owner &lt;email&gt; [--name &lt;name&gt; | --into &lt;slug&gt;]</c> reads
/// one into a new workspace (or into a new folder of an existing one). Both run with the server's own connection, while
/// it runs; see docs/workspace-export.md. ADR 0087: <c>--seal-to &lt;public key file&gt;</c> seals the file to an ML-KEM-768
/// public key, and <c>--ml-kem-private-key &lt;file&gt;</c> opens it again to import it.
/// </summary>
public static class WorkspaceCommands
{
    public const int Done = 0;
    public const int Failed = 1;
    public const int Usage = 2;

    public static async Task<int> ExportAsync(IServiceProvider services, string[] args, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        var positional = Positional(args);
        if (positional.Count != 2)
        {
            await output.WriteLineAsync("Usage: workspace export <workspace slug> <file> [--seal-to <ML-KEM public key file>] [--overwrite]");
            await output.WriteLineAsync("The slug is the workspace's name in its address: acme in /w/acme. The file holds everything in the workspace, unredacted originals included: keep it as safe as a backup.");
            await output.WriteLineAsync("--seal-to seals the file to an ML-KEM-768 public key (nabu keys new-ml-kem): only its private key opens it.");
            return Usage;
        }

        var sealToPath = Option(args, "--seal-to");
        if (args.Contains("--seal-to") && sealToPath is null)
        {
            await output.WriteLineAsync("--seal-to needs the public key file: --seal-to <ML-KEM public key file>.");
            return Usage;
        }

        var slug = positional[0].Trim().ToLowerInvariant();
        var path = Path.GetFullPath(positional[1]);
        if (File.Exists(path) && !args.Contains("--overwrite"))
        {
            await output.WriteLineAsync($"{path} already exists. Add --overwrite to replace it.");
            return Usage;
        }

        using var sealTo = sealToPath is null ? null : await ReadKeyAsync(() => MlKemKeys.ReadPublicKey(sealToPath), "--seal-to", output);
        if (sealToPath is not null && sealTo is null)
        {
            return Failed;
        }

        await using var scope = services.CreateAsyncScope();
        var workspaceId = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Workspaces.AsNoTracking()
            .Where(w => w.Slug == slug)
            .Select(w => (Guid?)w.Id)
            .SingleOrDefaultAsync();
        if (workspaceId is null)
        {
            await output.WriteLineAsync($"There is no workspace at /w/{slug}.");
            return Failed;
        }

        // Written next to the file, then moved into place, so a failed export never leaves half a file under its name.
        var partial = path + ".partial";
        try
        {
            WorkspaceExportResult result;
            var exporter = scope.ServiceProvider.GetRequiredService<WorkspaceExporter>();
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                // ADR 0087: sealed as it is written, so the zip never reaches the disk unsealed.
                result = sealTo is null
                    ? await exporter.ExportAsync(workspaceId.Value, file, CancellationToken.None)
                    : await SealedWorkspaceFile.SealAsync(sealTo, file, sealing => exporter.ExportAsync(workspaceId.Value, sealing, CancellationToken.None), CancellationToken.None);
            }

            File.Move(partial, path, overwrite: true);
            await output.WriteLineAsync($"Workspace {result.WorkspaceName} written to {path}: {result.Guides} guides, {result.Steps} steps, {result.Comments} comments, {result.Pages} pages and {result.Files} files ({result.FileBytes:N0} bytes).");
            if (sealTo is not null)
            {
                await output.WriteLineAsync($"It is sealed with {PostQuantumEnvelope.Algorithm.Name} to the public key with SHA-256 {MlKemKeys.PublicKeySha256(sealTo)}: import it with --ml-kem-private-key and that key's private key.");
            }

            foreach (var missing in result.MissingFiles)
            {
                await output.WriteLineAsync($"Not found in storage, so not in the file: {missing}");
            }

            return Done;
        }
        catch (Exception ex) when (ex is InvalidOperationException or SqlException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            File.Delete(partial);
            await output.WriteLineAsync("The export failed: " + ex.Message);
            return Failed;
        }
    }

    public static async Task<int> ImportAsync(IServiceProvider services, string[] args, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        var positional = Positional(args);
        var owner = Option(args, "--owner");
        var name = Option(args, "--name");
        var into = Option(args, "--into");
        if (positional.Count != 1 || string.IsNullOrWhiteSpace(owner) || (name is not null && into is not null))
        {
            await output.WriteLineAsync("Usage: workspace import <file> --owner <email> [--name <new workspace name> | --into <workspace slug>] [--ml-kem-private-key <file>]");
            await output.WriteLineAsync("Makes a new workspace with the person --owner names as its Owner, or with --into puts everything in a new folder of an existing workspace, of which they must be an Owner or Admin.");
            await output.WriteLineAsync("--ml-kem-private-key opens a file sealed with export --seal-to, with the private key of that public key.");
            return Usage;
        }

        var keyPath = Option(args, "--ml-kem-private-key");
        if (args.Contains("--ml-kem-private-key") && keyPath is null)
        {
            await output.WriteLineAsync("--ml-kem-private-key needs the private key file: --ml-kem-private-key <file>.");
            return Usage;
        }

        var path = Path.GetFullPath(positional[0]);
        if (!File.Exists(path))
        {
            await output.WriteLineAsync($"There is no file {path}.");
            return Failed;
        }

        await using var scope = services.CreateAsyncScope();
        try
        {
            WorkspaceImportReport report;
            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Stream? opened = null;
                if (SealedWorkspaceFile.IsSealed(file))
                {
                    // ADR 0087: opened into a temporary file first; the importer checks what it holds as for any file.
                    if (keyPath is null)
                    {
                        await output.WriteLineAsync(
                            $"{path} is sealed with ML-KEM (post-quantum, ADR 0087). Give the private key of the public key it was sealed to " +
                            "(its SHA-256 was printed by the export): --ml-kem-private-key <file>. Nothing was imported.");
                        return Failed;
                    }

                    using var key = await ReadKeyAsync(() => MlKemKeys.ReadPrivateKey(keyPath), "--ml-kem-private-key", output);
                    if (key is null)
                    {
                        return Failed;
                    }

                    opened = await SealedWorkspaceFile.OpenAsync(key, file, CancellationToken.None);
                }

                await using (opened)
                {
                    report = await scope.ServiceProvider.GetRequiredService<WorkspaceImporter>().ImportAsync(
                        opened ?? file,
                        new WorkspaceImportRequest { ImporterEmail = owner, Name = name, IntoSlug = into },
                        CancellationToken.None);
                }
            }

            await WriteReportAsync(report, output);
            return Done;
        }
        catch (Exception ex) when (ex is InvalidOperationException or SqlException or IOException or UnauthorizedAccessException)
        {
            await output.WriteLineAsync("The import failed, and nothing was imported: " + ex.Message);
            return Failed;
        }
    }

    private static async Task WriteReportAsync(WorkspaceImportReport report, TextWriter output)
    {
        await output.WriteLineAsync(report.FolderId is null
            ? $"Imported as the new workspace {report.WorkspaceName}, at /w/{report.Slug}."
            : $"Imported into a new Restricted folder of {report.WorkspaceName} (/w/{report.Slug}); only Owners and Admins see it until they share it.");
        await output.WriteLineAsync($"{report.Guides} guides with {report.Steps} steps and {report.Images} images, {report.Pages} pages, {report.Folders} folders, {report.Tags} tags, {report.Teams} teams, {report.Grants} grants and {report.Comments} comments.");
        await output.WriteLineAsync($"{report.PeopleMatched} people matched by email address; {report.Members} made members.");
        if (report.Unmatched.Count > 0)
        {
            await output.WriteLineAsync($"{report.Unmatched.Count} people have no account here (or no membership), so what was theirs went to the importing person:");
            foreach (var person in report.Unmatched)
            {
                await output.WriteLineAsync($"  {person.Name} <{person.Email ?? "no address"}>: {person.GuidesReassigned} guides and {person.PagesReassigned} pages reassigned, {person.GrantsDropped} grants left out, {person.CommentsReattributed} comments kept under the importer's name.");
            }
        }

        foreach (var note in report.Notes)
        {
            await output.WriteLineAsync("Note: " + note);
        }
    }

    /// <summary>ADR 0087: reads an ML-KEM key for an option, or says why it cannot and returns null.</summary>
    private static async Task<MLKem?> ReadKeyAsync(Func<MLKem> read, string option, TextWriter output)
    {
        try
        {
            return read();
        }
        catch (PlatformNotSupportedException)
        {
            await output.WriteLineAsync(MlKemKeys.NotSupportedMessage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            await output.WriteLineAsync($"{option}: {ex.Message}");
        }

        return null;
    }

    /// <summary>The arguments after "workspace export|import" that are neither options nor their values.</summary>
    private static List<string> Positional(string[] args)
    {
        var values = new List<string>();
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] is "--owner" or "--name" or "--into" or "--seal-to" or "--ml-kem-private-key")
            {
                i++;
            }
            else if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                values.Add(args[i]);
            }
        }

        return values;
    }

    private static string? Option(string[] args, string option)
    {
        var index = Array.IndexOf(args, option);
        return index >= 0 && index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal) ? args[index + 1] : null;
    }
}
