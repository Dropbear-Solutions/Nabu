using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Jobs;

namespace Nabu.Web.Configuration;

/// <summary>
/// NFR-08: background work that failed for good, for the server's operator. <c>dotnet Nabu.Web.dll jobs list</c> lists
/// the jobs that failed (ID, type, attempts, when, workspace and last error), newest first; <c>jobs list --all</c> first
/// counts the jobs waiting, running and failed, by type. <c>jobs retry &lt;id&gt;</c> puts a failed job back in the queue
/// with its attempts reset, and <c>jobs retry --failed --yes</c> every failed job; the running server's workers take
/// them within seconds. Each job put back is recorded in the audit log, with no actor: the operator did it.
/// </summary>
public static class JobCommands
{
    public const int Done = 0;
    public const int NotFound = 1;
    public const int Usage = 2;

    /// <summary>Some jobs cannot be tried again (what they were for is gone); the output says which and why.</summary>
    public const int Incomplete = 3;

    public static async Task<int> ListAsync(IServiceProvider services, IReadOnlyList<string> arguments, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(output);
        if (arguments.Any(a => a != "--all"))
        {
            await output.WriteLineAsync("Usage: jobs list, or jobs list --all to count the jobs waiting and running too");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<FailedJobService>();
        if (arguments.Contains("--all"))
        {
            var counts = await jobs.CountAsync(CancellationToken.None);
            if (counts.Count == 0)
            {
                await output.WriteLineAsync("No job is waiting or running.");
            }
            else
            {
                var width = Math.Max(4, counts.Max(c => c.Type.Length));
                await output.WriteLineAsync(Line($"{"Type".PadRight(width)}  {"Pending",7}  {"Running",7}  {"Failed",7}"));
                foreach (var count in counts)
                {
                    await output.WriteLineAsync(Line($"{count.Type.PadRight(width)}  {count.Pending,7}  {count.Running,7}  {count.Failed,7}"));
                }
            }

            await output.WriteLineAsync();
        }

        var failed = await jobs.ListAsync(CancellationToken.None);
        if (failed.Count == 0)
        {
            await output.WriteLineAsync("No job has failed.");
            return Done;
        }

        var workspaceIds = failed.Select(j => j.WorkspaceId).OfType<Guid>().Distinct().ToList();
        var workspaces = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Workspaces.AsNoTracking()
            .Where(w => workspaceIds.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.Slug ?? w.Id.ToString());
        await output.WriteLineAsync(failed.Count == 1 ? "1 job failed for good:" : Line($"{failed.Count} jobs failed for good, newest first:"));
        foreach (var job in failed)
        {
            var workspace = job.WorkspaceId is { } id ? " in workspace " + workspaces.GetValueOrDefault(id, id.ToString()) : string.Empty;
            await output.WriteLineAsync(Line($"{job.Id}  {job.Type}  {Attempts(job.Attempts)}  failed {job.FailedUtc:yyyy-MM-dd HH:mm:ss} UTC{workspace}"));
            if (job.LastError is { Length: > 0 } error)
            {
                await output.WriteLineAsync("    " + error.ReplaceLineEndings(" "));
            }
        }

        await output.WriteLineAsync("Try one again with \"jobs retry <ID>\", or every one with \"jobs retry --failed --yes\".");
        return Done;
    }

    public static async Task<int> RetryAsync(IServiceProvider services, IReadOnlyList<string> arguments, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(output);
        var all = arguments.Contains("--failed");
        var id = arguments.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        Guid jobId = default;
        if (all == (id is not null) || (all && !arguments.Contains("--yes")) || (id is not null && !Guid.TryParse(id, out jobId)))
        {
            await output.WriteLineAsync("Usage: jobs retry <job ID>, or jobs retry --failed --yes to try every failed job again");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<FailedJobService>();
        if (!all)
        {
            var result = await jobs.RetryAsync(jobId, CancellationToken.None);
            switch (result.Outcome)
            {
                case JobRetryOutcome.Retried:
                    await output.WriteLineAsync(Line($"Job {jobId} is back in the queue; the server runs it in a moment."));
                    return Done;
                case JobRetryOutcome.NotFound:
                    await output.WriteLineAsync(Line($"No failed job has the ID {jobId}. \"jobs list\" lists them."));
                    return NotFound;
                default:
                    await output.WriteLineAsync(Line($"Job {jobId} cannot be tried again: {result.Reason}"));
                    return Incomplete;
            }
        }

        var failed = await jobs.ListAsync(CancellationToken.None);
        if (failed.Count == 0)
        {
            await output.WriteLineAsync("No job has failed.");
            return Done;
        }

        var retried = 0;
        var refused = 0;
        foreach (var job in failed)
        {
            var result = await jobs.RetryAsync(job.Id, CancellationToken.None);
            if (result.Succeeded)
            {
                retried++;
            }
            else if (result.Outcome == JobRetryOutcome.Refused)
            {
                refused++;
                await output.WriteLineAsync(Line($"Job {job.Id} ({job.Type}) cannot be tried again: {result.Reason}"));
            }
        }

        await output.WriteLineAsync(retried == 1
            ? "1 failed job is back in the queue; the server runs it in a moment."
            : Line($"{retried} failed jobs are back in the queue; the server runs them in a moment."));
        return refused > 0 ? Incomplete : Done;
    }

    private static string Attempts(int attempts) => attempts == 1 ? "1 attempt" : Line($"{attempts} attempts");

    // Operator output is in English with invariant numbers and dates, like the server's log.
    private static string Line(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
