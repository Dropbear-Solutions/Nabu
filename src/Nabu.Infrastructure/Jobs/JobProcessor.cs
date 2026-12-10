using System.Data;
using System.Globalization;
using System.Data.Common;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Jobs;

/// <summary>
/// Claims, runs and settles one job at a time. Claiming uses <c>UPDLOCK, READPAST, ROWLOCK</c> so concurrent
/// workers (threads or processes) never take the same row; a lease makes jobs from crashed workers reclaimable.
/// </summary>
public sealed class JobProcessor(
    IServiceScopeFactory scopeFactory,
    JobHandlerRegistry registry,
    TimeProvider clock,
    IDataProtectionProvider dataProtection,
    IOptions<JobOptions> options,
    ILogger<JobProcessor> logger)
{
    private const string ClaimSql = """
        WITH next AS (
            SELECT TOP (1) *
            FROM [Jobs] WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE (([Status] = 0 AND [RunAfterUtc] <= @now)
               OR ([Status] = 1 AND [LockedUntilUtc] < @now))/*filter*/
            ORDER BY [RunAfterUtc], [CreatedUtc]
        )
        UPDATE next
        SET [Status] = 1, [LockedUntilUtc] = @leaseUntil, [LockedBy] = @worker, [Attempts] = [Attempts] + 1
        OUTPUT inserted.[Id], inserted.[Type], inserted.[PayloadJson], inserted.[PayloadProtected], inserted.[Attempts], inserted.[MaxAttempts], inserted.[WorkspaceId];
        """;

    private const string CompleteSql = """
        UPDATE [Jobs]
        SET [Status] = 2, [CompletedUtc] = @now, [LockedUntilUtc] = NULL, [LockedBy] = NULL, [LastError] = NULL,
            [PayloadJson] = CASE WHEN @erase = 1 THEN N'{}' ELSE [PayloadJson] END
        WHERE [Id] = @id AND [LockedBy] = @worker;
        """;

    private const string FailSql = """
        UPDATE [Jobs]
        SET [Status] = @status, [RunAfterUtc] = @runAfter, [LockedUntilUtc] = NULL, [LockedBy] = NULL,
            [LastError] = @error, [CompletedUtc] = @completed
        WHERE [Id] = @id AND [LockedBy] = @worker;
        """;

    private const string CleanupSql = "DELETE TOP (500) FROM [Jobs] WHERE [Status] = 2 AND [CompletedUtc] < @cutoff;";

    /// <summary>Processes the next due job, if any. Returns false when the queue had nothing to do.</summary>
    public Task<bool> ProcessNextAsync(string workerId, CancellationToken cancellationToken) =>
        ProcessNextAsync(workerId, JobFilter.All, cancellationToken);

    /// <summary>Processes the next due job that <paramref name="filter"/> takes, if any (NFR-08: job lanes).</summary>
    public async Task<bool> ProcessNextAsync(string workerId, JobFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var claimed = await ClaimAsync(workerId, filter, cancellationToken);
        if (claimed is null)
        {
            return false;
        }

        if (!registry.TryGet(claimed.Type, out var registration))
        {
            await FailAsync(claimed, workerId, $"No handler is registered for job type '{claimed.Type}'.", dead: true, cancellationToken);
            return true;
        }

        if (claimed.Attempts > claimed.MaxAttempts)
        {
            await FailAsync(claimed, workerId, "The job's lease expired on its final attempt (the worker stopped).", dead: true, cancellationToken);
            return true;
        }

        // DEP-10 (ADR 0053): one span per attempt, with its type and outcome; never the payload.
        using var activity = Observability.NabuTelemetry.Source.StartActivity("job " + claimed.Type, System.Diagnostics.ActivityKind.Internal);
        activity?.SetTag("nabu.job.type", claimed.Type);
        activity?.SetTag("nabu.job.attempt", claimed.Attempts);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var json = claimed.PayloadProtected
                ? dataProtection.CreateProtector(JobQueue.ProtectionPurpose).Unprotect(claimed.PayloadJson)
                : claimed.PayloadJson;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.Value.Lease);
            await using var scope = scopeFactory.CreateAsyncScope();
            var context = new JobContext(claimed.Id, claimed.Attempts) { WorkspaceId = claimed.WorkspaceId };
            await registration.Invoke(scope.ServiceProvider, json, context, timeout.Token);

            await ExecuteAsync(CompleteSql, cancellationToken,
                ("@now", Now()), ("@erase", registration.IsSensitive), ("@id", claimed.Id), ("@worker", workerId));
            logger.LogInformation("Job {JobId} ({JobType}) succeeded on attempt {Attempt}.", claimed.Id, claimed.Type, claimed.Attempts);
            Record(claimed.Type, "succeeded", started, activity);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down: leave the lease to expire so another worker retries the job.
            throw;
        }
#pragma warning disable CA1031 // Any handler failure is recorded on the job and retried.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var dead = claimed.Attempts >= claimed.MaxAttempts;
            var error = Describe(ex);
            await FailAsync(claimed, workerId, error, dead, cancellationToken);
            Record(claimed.Type, dead ? "failed" : "retried", started, activity);
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
            if (dead)
            {
                logger.LogError("Job {JobId} ({JobType}) failed permanently after {Attempts} attempts: {Error}", claimed.Id, claimed.Type, claimed.Attempts, error);
            }
            else
            {
                logger.LogWarning("Job {JobId} ({JobType}) failed on attempt {Attempt} and will be retried: {Error}", claimed.Id, claimed.Type, claimed.Attempts, error);
            }
        }

        return true;
    }

    /// <summary>DEP-10: the job's outcome and duration, as a metric and on its span.</summary>
    private static void Record(string type, string outcome, long started, System.Diagnostics.Activity? activity)
    {
        var tags = new System.Diagnostics.TagList { { "nabu.job.type", type }, { "nabu.job.outcome", outcome } };
        Observability.NabuTelemetry.JobsFinished.Add(1, tags);
        Observability.NabuTelemetry.JobDuration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("nabu.job.type", type));
        activity?.SetTag("nabu.job.outcome", outcome);
    }

    /// <summary>Deletes succeeded jobs older than <see cref="JobOptions.RetainSucceededFor"/>.</summary>
    public Task<int> CleanupAsync(CancellationToken cancellationToken) =>
        ExecuteAsync(CleanupSql, cancellationToken, ("@cutoff", Now() - options.Value.RetainSucceededFor));

    // Exception type and message only: never payloads, message bodies or stack traces with arguments.
    internal static string Describe(Exception ex)
    {
        var text = $"{ex.GetType().Name}: {ex.Message}";
        return text.Length <= 2000 ? text : text[..2000];
    }

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;

    private async Task<ClaimedJob?> ClaimAsync(string workerId, JobFilter filter, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var condition = string.Empty;
        if (filter.Only is { } only)
        {
            condition = " AND [Type] = @only";
            AddParameter(command, "@only", only);
        }
        else if (filter.Except.Count > 0)
        {
            condition = " AND [Type] NOT IN (" + string.Join(", ", filter.Except.Select((_, i) => "@except" + i.ToString(CultureInfo.InvariantCulture))) + ")";
            for (var i = 0; i < filter.Except.Count; i++)
            {
                AddParameter(command, "@except" + i.ToString(CultureInfo.InvariantCulture), filter.Except[i]);
            }
        }

        command.CommandText = ClaimSql.Replace("/*filter*/", condition, StringComparison.Ordinal);
        var now = Now();
        AddParameter(command, "@now", now);
        AddParameter(command, "@leaseUntil", now + options.Value.Lease);
        AddParameter(command, "@worker", workerId);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ClaimedJob(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetInt32(4), reader.GetInt32(5),
            await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetGuid(6));
    }

    private Task<int> FailAsync(ClaimedJob job, string workerId, string error, bool dead, CancellationToken cancellationToken)
    {
        var now = Now();
        var runAfter = dead ? now : now + RetryPolicy.DelayAfter(job.Attempts, Random.Shared.NextDouble());
        return ExecuteAsync(FailSql, cancellationToken,
            ("@status", (int)(dead ? JobStatus.Failed : JobStatus.Pending)),
            ("@runAfter", runAfter),
            ("@error", error),
            ("@completed", dead ? now : DBNull.Value),
            ("@id", job.Id),
            ("@worker", workerId));
    }

    private async Task<int> ExecuteAsync(string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            AddParameter(command, name, value);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        if (value is DateTime)
        {
            ((SqlParameter)parameter).SqlDbType = SqlDbType.DateTime2;
        }

        command.Parameters.Add(parameter);
    }

    private sealed record ClaimedJob(Guid Id, string Type, string PayloadJson, bool PayloadProtected, int Attempts, int MaxAttempts, Guid? WorkspaceId);
}
