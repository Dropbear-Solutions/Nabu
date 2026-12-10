using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Jobs;
using Nabu.Core.Webhooks;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Webhooks;

/// <summary>EXT-03 (ADR 0065): one try of a webhook delivery. A failed try queues the next one itself.</summary>
public sealed record DeliverWebhookJob(Guid DeliveryId) : IJobPayload
{
    public static string JobType => "webhook.deliver";

    /// <summary>Retries of the job are for Nabu's own failures (its database); the receiver's have their own schedule.</summary>
    public static int MaxAttempts => 3;
}

internal sealed partial class DeliverWebhookJobHandler(
    NabuDbContext db,
    WebhookSender sender,
    IJobQueue jobs,
    TimeProvider time,
    ILogger<DeliverWebhookJobHandler> logger) : IJobHandler<DeliverWebhookJob>
{
    public async Task HandleAsync(DeliverWebhookJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var delivery = await db.WebhookDeliveries.SingleOrDefaultAsync(d => d.Id == payload.DeliveryId, cancellationToken);
        if (delivery is not { Status: WebhookDeliveryStatus.Pending })
        {
            return;
        }

        var webhook = await db.Webhooks.AsNoTracking().SingleOrDefaultAsync(w => w.Id == delivery.WebhookId, cancellationToken);
        if (webhook is null)
        {
            return;
        }

        if (!webhook.Enabled && delivery.Event != WebhookEvents.Ping)
        {
            delivery.Status = WebhookDeliveryStatus.Failed;
            delivery.Error = WebhookFailures.TurnedOff;
            delivery.NextAttemptUtc = null;
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var attempt = await sender.SendAsync(webhook, delivery, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        delivery.Attempts++;
        delivery.LastAttemptUtc = now;
        delivery.ResponseStatus = attempt.Status;
        delivery.Error = attempt.Error;
        delivery.DurationMs = attempt.DurationMs;
        var host = Uri.TryCreate(webhook.Url, UriKind.Absolute, out var url) ? url.Host : "?";
        if (attempt.Succeeded)
        {
            delivery.Status = WebhookDeliveryStatus.Succeeded;
            delivery.NextAttemptUtc = null;
            LogDelivered(logger, delivery.Event, webhook.Id, host, attempt.Status, delivery.Attempts);
        }
        else if (delivery.Event != WebhookEvents.Ping && WebhookRetries.NextAttemptUtc(delivery.CreatedUtc, delivery.Attempts, now) is { } next)
        {
            delivery.NextAttemptUtc = next;
            jobs.Enqueue(new DeliverWebhookJob(delivery.Id), next, delivery.WorkspaceId);
            LogRetrying(logger, delivery.Event, webhook.Id, host, attempt.Error, attempt.Status, delivery.Attempts, next);
        }
        else
        {
            delivery.Status = WebhookDeliveryStatus.Failed;
            delivery.NextAttemptUtc = null;
            LogGaveUp(logger, delivery.Event, webhook.Id, host, attempt.Error, attempt.Status, delivery.Attempts);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    // Only the host is logged: the rest of a webhook's address can hold a secret of the receiver's.
    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookId} ({Host}) received {Event} with {Status} on try {Attempt}.")]
    private static partial void LogDelivered(ILogger logger, string @event, Guid webhookId, string host, int? status, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {WebhookId} ({Host}) did not take {Event} ({Error}, status {Status}) on try {Attempt}; trying again at {NextUtc:o}.")]
    private static partial void LogRetrying(ILogger logger, string @event, Guid webhookId, string host, string? error, int? status, int attempt, DateTime nextUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {WebhookId} ({Host}) did not take {Event} ({Error}, status {Status}) after {Attempt} tries; giving up.")]
    private static partial void LogGaveUp(ILogger logger, string @event, Guid webhookId, string host, string? error, int? status, int attempt);
}

/// <summary>Deletes finished deliveries after <see cref="WebhookOptions.DeliveryRetentionDays"/>: the webhooks' logs.</summary>
internal sealed class WebhookCleanupTask(NabuDbContext db, Microsoft.Extensions.Options.IOptions<WebhookOptions> options, TimeProvider time) : IMaintenanceTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow().UtcDateTime.AddDays(-options.Value.DeliveryRetentionDays);
        while (await db.WebhookDeliveries
                   .Where(d => d.Status != WebhookDeliveryStatus.Pending && d.CreatedUtc < cutoff)
                   .Take(1000)
                   .ExecuteDeleteAsync(cancellationToken) == 1000)
        {
        }
    }
}
