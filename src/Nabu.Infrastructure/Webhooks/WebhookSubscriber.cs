using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Jobs;
using Nabu.Core.Webhooks;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;

namespace Nabu.Infrastructure.Webhooks;

/// <summary>
/// EXT-03 (ADR 0065): turns each committed event that webhooks send into a delivery for every webhook of its workspace
/// that is on and wants it, with its first try queued in the same transaction. An event delivered twice makes no second
/// delivery (one per webhook and event, kept by a unique index).
/// </summary>
internal sealed class WebhookSubscriber(NabuDbContext db, WebhookPayloads payloads, IJobQueue jobs, TimeProvider time) : IOutboxSubscriber
{
    private const int Attempts = 3;

    public async Task HandleAsync(DeliveredEvent delivered, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        if (delivered.WorkspaceId is not { } workspaceId || WebhookPayloads.Map(delivered.Event) is not { } of)
        {
            return;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await AddDeliveriesAsync(delivered, workspaceId, of, cancellationToken);
                return;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } && attempt < Attempts)
            {
                // Delivered twice at the same moment: the other delivery made some of them. Look again.
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task AddDeliveriesAsync(DeliveredEvent delivered, Guid workspaceId, WebhookEventOf of, CancellationToken cancellationToken)
    {
        var webhooks = (await db.Webhooks.AsNoTracking()
                .Where(w => w.WorkspaceId == workspaceId && w.Enabled)
                .Select(w => new { w.Id, w.Events })
                .ToListAsync(cancellationToken))
            .Where(w => WebhookEvents.Split(w.Events).Contains(of.Event))
            .Select(w => w.Id)
            .ToList();
        if (webhooks.Count == 0)
        {
            return;
        }

        var done = await db.WebhookDeliveries.AsNoTracking()
            .Where(d => d.EventId == delivered.MessageId)
            .Select(d => d.WebhookId)
            .ToListAsync(cancellationToken);
        var waiting = webhooks.Except(done).ToList();
        if (waiting.Count == 0 || await payloads.BuildAsync(delivered, of, cancellationToken) is not { } payload)
        {
            return;
        }

        var now = time.GetUtcNow().UtcDateTime;
        foreach (var webhookId in waiting)
        {
            var delivery = new WebhookDelivery
            {
                WebhookId = webhookId,
                WorkspaceId = workspaceId,
                EventId = delivered.MessageId,
                Event = of.Event,
                Payload = payload,
                CreatedUtc = now,
                NextAttemptUtc = now,
            };
            db.WebhookDeliveries.Add(delivery);
            jobs.Enqueue(new DeliverWebhookJob(delivery.Id), workspaceId: workspaceId);
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
