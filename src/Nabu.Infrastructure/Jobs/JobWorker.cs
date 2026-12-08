using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Jobs;

namespace Nabu.Infrastructure.Jobs;

/// <summary>NFR-08: polls the Jobs table and runs due jobs. Several instances of the app can run side by side.</summary>
internal sealed class JobWorker(
    JobProcessor processor,
    JobSignal signal,
    IServiceScopeFactory scopes,
    IOptions<JobOptions> options,
    IEnumerable<JobLane> lanes,
    ILogger<JobWorker> logger)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.WorkerEnabled)
        {
            logger.LogInformation("The background job worker is disabled (Jobs:WorkerEnabled=false).");
            return Task.CompletedTask;
        }

        // NFR-08: job types with a lane of their own run only on its workers; the general workers take the rest.
        var own = lanes.DistinctBy(l => l.JobType).ToList();
        var everythingElse = JobFilter.AllBut([.. own.Select(l => l.JobType)]);
        var count = Math.Clamp(settings.WorkerCount, 1, 16);
        var process = $"{Environment.MachineName}/{Environment.ProcessId}";
        var loops = Enumerable.Range(0, count)
            .Select(i => RunLoopAsync($"{process}/{i}", everythingElse, i == 0, stoppingToken))
            .Concat(own.SelectMany(lane => Enumerable.Range(0, lane.Workers)
                .Select(i => RunLoopAsync($"{process}/{lane.JobType}/{i}", JobFilter.OnlyType(lane.JobType), false, stoppingToken))));
        return Task.WhenAll(loops);
    }

    private async Task RunLoopAsync(string workerId, JobFilter filter, bool doesCleanup, CancellationToken stoppingToken)
    {
        var nextCleanup = DateTime.UtcNow.AddMinutes(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await processor.ProcessNextAsync(workerId, filter, stoppingToken))
                {
                    continue;
                }

                if (doesCleanup && DateTime.UtcNow >= nextCleanup)
                {
                    nextCleanup = DateTime.UtcNow.AddHours(1);
                    await processor.CleanupAsync(stoppingToken);
                    await RunMaintenanceAsync(stoppingToken);
                }

                await signal.WaitAsync(options.Value.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Keep polling when the database is briefly unavailable.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogError(ex, "The job worker {WorkerId} hit an error; retrying shortly.", workerId);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task RunMaintenanceAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        foreach (var task in scope.ServiceProvider.GetServices<IMaintenanceTask>())
        {
            try
            {
                await task.RunAsync(stoppingToken);
            }
#pragma warning disable CA1031 // One failing task must not stop the others or the worker.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                logger.LogError(ex, "Maintenance task {Task} failed; it runs again in an hour.", task.GetType().Name);
            }
        }
    }
}
