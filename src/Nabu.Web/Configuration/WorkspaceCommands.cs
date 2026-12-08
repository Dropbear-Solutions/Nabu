using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Workspaces;

namespace Nabu.Web.Configuration;

/// <summary>
/// EXP-08 (ADR 0051), for the server's operator:
/// <c>dotnet Nabu.Web.dll workspace export &lt;slug&gt; &lt;file&gt;</c> writes a workspace to a workspace file, and
/// <c>dotnet Nabu.Web.dll workspace import &lt;file&gt; --owner &lt;email&gt; [--name &lt;name&gt; | --into &lt;slug&gt;]</c> reads
/// one into a new workspace (or into a new folder of an existing one). Both run with the server's own connection, while
/// it runs; see docs/workspace-export.md.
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
            await output.WriteLineAsync("Usage: workspace export <workspace slug> <file> [--overwrite]");
            await output.WriteLineAsync("The slug is the workspace's name in its address: acme in /w/acme. The file holds everything in the workspace, unredacted originals included: keep it as safe as a backup.");
            return Usage;
        }

        var slug = positional[0].Trim().ToLowerInvariant();
        var path = Path.GetFullPath(positional[1]);
        if (File.Exists(path) && !args.Contains("--overwrite"))
        {
            await output.WriteLineAsync($"{path} already exists. Add --overwrite to replace it.");
            return Usage;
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
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                result = await scope.ServiceProvider.GetRequiredService<WorkspaceExporter>().ExportAsync(workspaceId.Value, file, CancellationToken.None);
            }

            File.Move(partial, path, overwrite: true);
            await output.WriteLineAsync($"Workspace {result.WorkspaceName} written to {path}: {result.Guides} guides, {result.Steps} steps, {result.Comments} comments, {result.Pages} pages and {result.Files} files ({result.FileBytes:N0} bytes).");
            foreach (var missing in result.MissingFiles)
            {
                await output.WriteLineAsync($"Not found in storage, so not in the file: {missing}");
            }

            return Done;
        }
        catch (Exception ex) when (ex is InvalidOperationException or SqlException or IOException or UnauthorizedAccessException)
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
            await output.WriteLineAsync("Usage: workspace import <file> --owner <email> [--name <new workspace name> | --into <workspace slug>]");
            await output.WriteLineAsync("Makes a new workspace with the person --owner names as its Owner, or with --into puts everything in a new folder of an existing workspace, of which they must be an Owner or Admin.");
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
                report = await scope.ServiceProvider.GetRequiredService<WorkspaceImporter>().ImportAsync(
                    file,
                    new WorkspaceImportRequest { ImporterEmail = owner, Name = name, IntoSlug = into },
                    CancellationToken.None);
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

    /// <summary>The arguments after "workspace export|import" that are neither options nor their values.</summary>
    private static List<string> Positional(string[] args)
    {
        var values = new List<string>();
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] is "--owner" or "--name" or "--into")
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
