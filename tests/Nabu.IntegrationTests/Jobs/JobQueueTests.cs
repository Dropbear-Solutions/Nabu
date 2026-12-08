using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Jobs;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Jobs;

/// <summary>NFR-08: the Jobs queue table claims rows safely, retries with back-off and survives worker crashes.</summary>
public sealed class JobQueueTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Runs_a_job_once_and_marks_it_succeeded()
    {
        await using var app = await JobsApp.StartAsync(sql);
        var id = await app.EnqueueAsync(new CountingJob("single"));

        (await app.ProcessNextAsync()).Should().BeTrue();
        (await app.ProcessNextAsync()).Should().BeFalse();

        app.Log.Counts["single"].Should().Be(1);
        var job = await app.GetAsync(id);
        job.Status.Should().Be(JobStatus.Succeeded);
        job.Attempts.Should().Be(1);
        job.LockedBy.Should().BeNull();
    }

    [Fact]
    public async Task Concurrent_workers_never_run_the_same_job_twice()
    {
        await using var app = await JobsApp.StartAsync(sql);
        for (var i = 0; i < 40; i++)
        {
            await app.EnqueueAsync(new CountingJob($"job-{i}"));
        }

        var workers = Enumerable.Range(0, 6).Select(w => Task.Run(async () =>
        {
            while (await app.ProcessNextAsync($"worker-{w}"))
            {
            }
        }));
        await Task.WhenAll(workers);

        app.Log.Counts.Should().HaveCount(40);
        app.Log.Counts.Values.Should().AllSatisfy(count => count.Should().Be(1));
    }

    [Fact]
    public async Task Failed_jobs_are_retried_with_back_off_then_marked_failed()
    {
        await using var app = await JobsApp.StartAsync(sql);
        var id = await app.EnqueueAsync(new FailingJob("payload-sentinel-123"));

        (await app.ProcessNextAsync()).Should().BeTrue();
        var afterFirst = await app.GetAsync(id);
        afterFirst.Status.Should().Be(JobStatus.Pending);
        afterFirst.Attempts.Should().Be(1);
        afterFirst.RunAfterUtc.Should().BeOnOrAfter(app.Clock.GetUtcNow().UtcDateTime.AddSeconds(29));
        afterFirst.LastError.Should().Be("InvalidOperationException: handler failed");

        // Not due yet: nothing to do until the back-off has passed.
        (await app.ProcessNextAsync()).Should().BeFalse();

        for (var attempt = 2; attempt <= FailingJob.MaxAttempts; attempt++)
        {
            app.Clock.Advance(TimeSpan.FromHours(2));
            (await app.ProcessNextAsync()).Should().BeTrue();
        }

        var final = await app.GetAsync(id);
        final.Status.Should().Be(JobStatus.Failed);
        final.Attempts.Should().Be(FailingJob.MaxAttempts);
        final.CompletedUtc.Should().NotBeNull();

        app.Clock.Advance(TimeSpan.FromDays(1));
        (await app.ProcessNextAsync()).Should().BeFalse("failed jobs are never retried automatically");
        app.Factory.Logs.AllText.Should().NotContain("payload-sentinel-123", "payloads are never logged");
    }

    [Fact]
    public async Task A_job_held_by_a_crashed_worker_is_reclaimed_after_its_lease_expires()
    {
        await using var app = await JobsApp.StartAsync(sql);
        var id = await app.EnqueueAsync(new CountingJob("crashed"));
        await app.ExecuteSqlAsync(
            "UPDATE Jobs SET Status = 1, Attempts = 1, LockedBy = 'dead-worker', LockedUntilUtc = DATEADD(minute, 5, @now) WHERE Id = @id",
            ("@id", id), ("@now", app.Clock.GetUtcNow().UtcDateTime));

        (await app.ProcessNextAsync()).Should().BeFalse("the lease is still valid");

        app.Clock.Advance(TimeSpan.FromMinutes(6));
        (await app.ProcessNextAsync()).Should().BeTrue();

        var job = await app.GetAsync(id);
        job.Status.Should().Be(JobStatus.Succeeded);
        job.Attempts.Should().Be(2);
        app.Log.Counts["crashed"].Should().Be(1);
    }

    [Fact]
    public async Task Sensitive_payloads_are_encrypted_in_the_table_and_erased_after_success()
    {
        await using var app = await JobsApp.StartAsync(sql);
        var id = await app.EnqueueAsync(new SensitiveJob("reset-link-https://nabu.test/reset?token=abc"));

        var stored = await app.GetAsync(id);
        stored.PayloadProtected.Should().BeTrue();
        stored.PayloadJson.Should().NotContain("reset-link");

        (await app.ProcessNextAsync()).Should().BeTrue();
        app.Log.Counts["reset-link-https://nabu.test/reset?token=abc"].Should().Be(1);
        (await app.GetAsync(id)).PayloadJson.Should().Be("{}");
    }

    [Fact]
    public async Task Jobs_with_an_unknown_type_fail_without_retrying()
    {
        await using var app = await JobsApp.StartAsync(sql);
        var id = await app.EnqueueAsync(new CountingJob("x"));
        await app.ExecuteSqlAsync("UPDATE Jobs SET Type = 'no.such.type' WHERE Id = @id", ("@id", id));

        (await app.ProcessNextAsync()).Should().BeTrue();
        var job = await app.GetAsync(id);
        job.Status.Should().Be(JobStatus.Failed);
        job.LastError.Should().Contain("no.such.type");
    }

    [Fact]
    public async Task Delayed_jobs_wait_until_they_are_due()
    {
        await using var app = await JobsApp.StartAsync(sql);
        await app.EnqueueAsync(new CountingJob("later"), app.Clock.GetUtcNow().UtcDateTime.AddMinutes(10));

        (await app.ProcessNextAsync()).Should().BeFalse();
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        (await app.ProcessNextAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_lane_takes_only_its_job_type_and_the_other_workers_leave_that_type_alone()
    {
        // NFR-08 (ADR 0065): webhooks get workers of their own, so a slow receiver cannot hold up other work.
        await using var app = await JobsApp.StartAsync(sql);
        var processor = app.Factory.Services.GetRequiredService<JobProcessor>();
        var laned = await app.EnqueueAsync(new CountingJob("laned"));
        var other = await app.EnqueueAsync(new SensitiveJob("other"));
        var ct = TestContext.Current.CancellationToken;

        (await processor.ProcessNextAsync("general", JobFilter.AllBut([CountingJob.JobType]), ct)).Should().BeTrue();
        (await app.GetAsync(other)).Status.Should().Be(JobStatus.Succeeded);
        (await processor.ProcessNextAsync("general", JobFilter.AllBut([CountingJob.JobType]), ct)).Should().BeFalse("the lane's type is not the general workers'");
        (await app.GetAsync(laned)).Status.Should().Be(JobStatus.Pending);

        var more = await app.EnqueueAsync(new SensitiveJob("more"));
        (await processor.ProcessNextAsync("lane", JobFilter.OnlyType(CountingJob.JobType), ct)).Should().BeTrue();
        (await app.GetAsync(laned)).Status.Should().Be(JobStatus.Succeeded);
        (await processor.ProcessNextAsync("lane", JobFilter.OnlyType(CountingJob.JobType), ct)).Should().BeFalse("a lane runs nothing else");
        (await app.GetAsync(more)).Status.Should().Be(JobStatus.Pending);
        app.Log.Counts["laned"].Should().Be(1);
    }

    [Fact]
    public async Task Cleanup_deletes_old_succeeded_jobs_only()
    {
        await using var app = await JobsApp.StartAsync(sql);
        var done = await app.EnqueueAsync(new CountingJob("old"));
        await app.ProcessNextAsync();
        var failing = await app.EnqueueAsync(new FailingJob("x"));

        app.Clock.Advance(TimeSpan.FromDays(8));
        await app.Factory.Services.GetRequiredService<JobProcessor>().CleanupAsync(TestContext.Current.CancellationToken);

        await using var scope = app.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        (await db.Jobs.AnyAsync(j => j.Id == done, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await db.Jobs.AnyAsync(j => j.Id == failing, TestContext.Current.CancellationToken)).Should().BeTrue();
    }
}

public sealed record CountingJob(string Key) : IJobPayload
{
    public static string JobType => "test.counting";
}

public sealed record FailingJob(string Data) : IJobPayload
{
    public static string JobType => "test.failing";

    public static int MaxAttempts => 3;
}

public sealed record SensitiveJob(string Secret) : IJobPayload
{
    public static string JobType => "test.sensitive";

    public static bool IsSensitive => true;
}

public sealed class JobLog
{
    public ConcurrentDictionary<string, int> Counts { get; } = new();
}

internal sealed class CountingJobHandler(JobLog log) : IJobHandler<CountingJob>
{
    public Task HandleAsync(CountingJob payload, JobContext context, CancellationToken cancellationToken)
    {
        log.Counts.AddOrUpdate(payload.Key, 1, (_, n) => n + 1);
        return Task.CompletedTask;
    }
}

internal sealed class FailingJobHandler : IJobHandler<FailingJob>
{
    public Task HandleAsync(FailingJob payload, JobContext context, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("handler failed");
}

internal sealed class SensitiveJobHandler(JobLog log) : IJobHandler<SensitiveJob>
{
    public Task HandleAsync(SensitiveJob payload, JobContext context, CancellationToken cancellationToken)
    {
        log.Counts.AddOrUpdate(payload.Secret, 1, (_, n) => n + 1);
        return Task.CompletedTask;
    }
}

/// <summary>A started app on a fresh database with test job handlers and a controllable clock.</summary>
internal sealed class JobsApp : IAsyncDisposable
{
    private JobsApp(NabuAppFactory factory, FakeTimeProvider clock, JobLog log)
    {
        Factory = factory;
        Clock = clock;
        Log = log;
    }

    public NabuAppFactory Factory { get; }

    public FakeTimeProvider Clock { get; }

    public JobLog Log { get; }

    public static Task<JobsApp> StartAsync(SqlServerFixture sql)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var log = new JobLog();
        var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.ServiceOverrides.Add(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(log);
            services.AddJobHandler<CountingJob, CountingJobHandler>();
            services.AddJobHandler<FailingJob, FailingJobHandler>();
            services.AddJobHandler<SensitiveJob, SensitiveJobHandler>();
        });
        _ = factory.Server;
        return Task.FromResult(new JobsApp(factory, clock, log));
    }

    public async Task<Guid> EnqueueAsync<TPayload>(TPayload payload, DateTime? runAfterUtc = null)
        where TPayload : IJobPayload
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var job = scope.ServiceProvider.GetRequiredService<IJobQueue>().Enqueue(payload, runAfterUtc);
        await scope.ServiceProvider.GetRequiredService<NabuDbContext>().SaveChangesAsync(TestContext.Current.CancellationToken);
        return job.Id;
    }

    public Task<bool> ProcessNextAsync(string worker = "test-worker") =>
        Factory.Services.GetRequiredService<JobProcessor>().ProcessNextAsync(worker, TestContext.Current.CancellationToken);

    public async Task<Job> GetAsync(Guid id)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Jobs.AsNoTracking().SingleAsync(j => j.Id == id, TestContext.Current.CancellationToken);
    }

    public async Task ExecuteSqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(Factory.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => Factory.DisposeAsync();
}
