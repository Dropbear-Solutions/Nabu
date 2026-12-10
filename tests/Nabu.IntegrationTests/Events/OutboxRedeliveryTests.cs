using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Events;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Events;

/// <summary>
/// NFR-08 (ADR 0022): an event whose delivery failed for good is delivered again hours later instead of being lost,
/// once, and only when no delivery of it waits or runs; the audit log records it once however often it was delivered.
/// </summary>
public sealed class OutboxRedeliveryTests(OutboxFixture app) : IClassFixture<OutboxFixture>
{
    private const string Owner = "owner@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_event_whose_delivery_failed_for_good_is_delivered_again_once()
    {
        await app.Factory.RunJobsAsync();
        var since = DateTime.UtcNow;
        var guide = await app.Factory.CreateGuideAsync(Owner, "Delivered at last");

        // A subscriber is down for longer than the ten tries of the delivery take.
        app.Subscriber.FailuresLeft = 1_000;
        try
        {
            (await app.Owner.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
            var message = (await app.MessagesAsync("guide.deleted", since)).Should().ContainSingle().Subject;
            var job = (await DeliveriesAsync(message.Id)).Should().ContainSingle().Subject;
            for (var attempt = 0; attempt < 12 && (await JobAsync(job.Id)).Status != JobStatus.Failed; attempt++)
            {
                await GuideData.ExecuteAsync(app.Factory, async db => await db.Jobs
                    .Where(j => j.Id == job.Id && j.Status == JobStatus.Pending)
                    .ExecuteUpdateAsync(set => set.SetProperty(j => j.RunAfterUtc, DateTime.UtcNow.AddMinutes(-1)), Ct));
                await app.Factory.RunJobsAsync();
            }

            var failed = await JobAsync(job.Id);
            failed.Status.Should().Be(JobStatus.Failed);
            failed.Attempts.Should().Be(DispatchOutboxMessage.MaxAttempts);
            app.Subscriber.FailuresLeft = 0;

            // Too soon: the event and its failure are recent.
            await RedeliverAsync();
            (await JobAsync(job.Id)).Status.Should().Be(JobStatus.Failed);

            // Hours later, with the subscriber back, the failed delivery is put back in the queue, once.
            await AgeAsync(message.Id, job.Id, TimeSpan.FromHours(7));
            await RedeliverAsync();
            await RedeliverAsync();
            var again = await JobAsync(job.Id);
            again.Status.Should().Be(JobStatus.Pending);
            again.Attempts.Should().Be(0);
            (await DeliveriesAsync(message.Id)).Should().ContainSingle("a delivery waits already, so no other is queued");

            await app.Factory.RunJobsAsync();
            (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.SingleAsync(m => m.Id == message.Id, Ct))).DispatchedUtc.Should().NotBeNull();
            app.Subscriber.Delivered.Where(d => d.MessageId == message.Id).Should().ContainSingle();
            (await AuditEntriesAsync(message.Id)).Should().Be(1, "the audit log records an event once, however often it is delivered");

            await RedeliverAsync();
            (await DeliveriesAsync(message.Id)).Should().ContainSingle().Which.Status.Should().Be(JobStatus.Succeeded);
            (await app.Factory.EventsAsync("job.retried")).Should().BeEmpty("redelivery is the server's own housekeeping, not someone trying work again");
        }
        finally
        {
            app.Subscriber.FailuresLeft = 0;
        }
    }

    [Fact]
    public async Task An_old_undelivered_event_gets_a_delivery_only_when_none_waits()
    {
        var old = DateTime.UtcNow.AddHours(-8);
        var waiting = new OutboxMessage { Type = "steps.reordered", PayloadJson = DomainEventRegistry.Serialize(new StepsReordered(Guid.NewGuid())), OccurredUtc = old };
        var orphan = new OutboxMessage { Type = "steps.reordered", PayloadJson = DomainEventRegistry.Serialize(new StepsReordered(Guid.NewGuid())), OccurredUtc = old };
        var ancient = new OutboxMessage
        {
            Type = "steps.reordered",
            PayloadJson = DomainEventRegistry.Serialize(new StepsReordered(Guid.NewGuid())),
            OccurredUtc = DateTime.UtcNow - OutboxRedeliveryTask.RedeliverWithin - TimeSpan.FromDays(1),
        };
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
            db.OutboxMessages.AddRange(waiting, orphan, ancient);

            // The delivery of one waits for its back-off; the other's job is gone (deleted by hand, say).
            scope.ServiceProvider.GetRequiredService<IJobQueue>().Enqueue(new DispatchOutboxMessage(waiting.Id), DateTime.UtcNow.AddHours(1));
            await db.SaveChangesAsync(Ct);
        }

        await RedeliverAsync();

        (await DeliveriesAsync(waiting.Id)).Should().ContainSingle().Which.RunAfterUtc.Should().BeAfter(DateTime.UtcNow, "its own delivery is left to run when due");
        (await DeliveriesAsync(orphan.Id)).Should().ContainSingle().Which.Status.Should().Be(JobStatus.Pending);
        (await DeliveriesAsync(ancient.Id)).Should().BeEmpty("an event that old is left to the operator");
        await app.Factory.RunJobsAsync();
        (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.SingleAsync(m => m.Id == orphan.Id, Ct))).DispatchedUtc.Should().NotBeNull();
        (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.SingleAsync(m => m.Id == waiting.Id, Ct))).DispatchedUtc.Should().BeNull();
    }

    private async Task RedeliverAsync()
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        foreach (var task in scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<OutboxRedeliveryTask>())
        {
            await task.RunAsync(Ct);
        }
    }

    /// <summary>Makes the event, and the end of its failed delivery, <paramref name="ago"/> old.</summary>
    private Task AgeAsync(Guid messageId, Guid jobId, TimeSpan ago)
    {
        var then = DateTime.UtcNow - ago;
        return GuideData.ExecuteAsync(app.Factory, async db =>
        {
            await db.OutboxMessages.Where(m => m.Id == messageId).ExecuteUpdateAsync(set => set.SetProperty(m => m.OccurredUtc, then), Ct);
            await db.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(j => j.CompletedUtc, then), Ct);
        });
    }

    private Task<List<Job>> DeliveriesAsync(Guid messageId) =>
        GuideData.QueryAsync(app.Factory, db => db.Jobs.AsNoTracking()
            .Where(j => j.Type == DispatchOutboxMessage.JobType && j.PayloadJson.Contains(messageId.ToString()))
            .ToListAsync(Ct));

    private Task<Job> JobAsync(Guid id) =>
        GuideData.QueryAsync(app.Factory, db => db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id, Ct));

    private async Task<int> AuditEntriesAsync(Guid messageId)
    {
        var audit = new SqlConnectionStringBuilder(app.Factory.ConnectionString)
        {
            InitialCatalog = new SqlConnectionStringBuilder(app.Factory.AppConnectionStrings.Audit).InitialCatalog,
        }.ConnectionString;
        await using var connection = new SqlConnection(audit);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand("SELECT COUNT(*) FROM [AuditEntries] WHERE [OutboxMessageId] = @id", connection);
        command.Parameters.AddWithValue("@id", messageId);
        return (int)(await command.ExecuteScalarAsync(Ct))!;
    }
}
