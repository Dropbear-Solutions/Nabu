using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Core.Jobs;
using Nabu.Core.Webhooks;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Security;

namespace Nabu.Infrastructure.Webhooks;

/// <summary>A webhook as its pages and the API show it, with its last delivery.</summary>
public sealed record WebhookView(
    Guid Id,
    string Name,
    string Url,
    IReadOnlyList<string> Events,
    bool Enabled,
    DateTime CreatedUtc,
    string? CreatedBy,
    DateTime UpdatedUtc,
    DateTime? PreviousSecretExpiresUtc,
    WebhookDeliveryView? LastDelivery);

/// <summary>One delivery in a webhook's log.</summary>
public sealed record WebhookDeliveryView(
    Guid Id,
    string Event,
    WebhookDeliveryStatus Status,
    int Attempts,
    DateTime CreatedUtc,
    DateTime? LastAttemptUtc,
    DateTime? NextAttemptUtc,
    int? ResponseStatus,
    string? Error,
    int? DurationMs,
    string Payload);

/// <summary>What a webhook is made or changed with.</summary>
public sealed record WebhookInput(string? Name, string? Url, IReadOnlyList<string?>? Events, bool Enabled = true);

/// <summary>A webhook's signing key, shown once: when it is made, and when it gets a new one.</summary>
public sealed record WebhookSecretView(Guid WebhookId, string Name, string Secret);

/// <summary>Why a webhook was refused, for one of its fields (<c>name</c>, <c>url</c> or <c>events</c>).</summary>
public sealed record WebhookError(string Field, string Message);

/// <summary>
/// EXT-03 and INT-08 (ADR 0065): the webhooks of a workspace, for its Owners and Admins (the callers check the role):
/// made with a name, an address and the events they want, given a signing key shown once, changed, turned off,
/// given a new key (the old one keeps signing for a day), tested, and deleted with their log. Every change is audited,
/// naming the address's host only.
/// </summary>
public sealed class WebhookService(
    NabuDbContext db,
    IDomainEvents events,
    WebhookSecrets secrets,
    WebhookAddresses addresses,
    IHostLookup lookup,
    WebhookPayloads payloads,
    IJobQueue jobs,
    IOptionsMonitor<WebhookOptions> options,
    TimeProvider time,
    IStringLocalizer l)
{
    /// <summary>How long the key before a new one keeps signing, so receivers can switch without missing messages.</summary>
    public static readonly TimeSpan PreviousSecretLifetime = TimeSpan.FromHours(24);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<WebhookView>> ListAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var rows = await (from w in db.Webhooks.AsNoTracking()
                          where w.WorkspaceId == workspaceId
                          join u in db.Users on w.CreatedById equals u.Id into creators
                          from u in creators.DefaultIfEmpty()
                          orderby w.CreatedUtc
                          select new { Webhook = w, CreatedBy = u == null ? null : u.DisplayName }).ToListAsync(cancellationToken);
        var views = new List<WebhookView>(rows.Count);
        foreach (var row in rows)
        {
            views.Add(View(row.Webhook, row.CreatedBy, await LastDeliveryAsync(row.Webhook.Id, cancellationToken)));
        }

        return views;
    }

    /// <summary>One of the workspace's webhooks; null for one of another workspace.</summary>
    public async Task<WebhookView?> GetAsync(Guid workspaceId, Guid webhookId, CancellationToken cancellationToken)
    {
        var row = await (from w in db.Webhooks.AsNoTracking()
                         where w.WorkspaceId == workspaceId && w.Id == webhookId
                         join u in db.Users on w.CreatedById equals u.Id into creators
                         from u in creators.DefaultIfEmpty()
                         select new { Webhook = w, CreatedBy = u == null ? null : u.DisplayName }).SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : View(row.Webhook, row.CreatedBy, await LastDeliveryAsync(webhookId, cancellationToken));
    }

    public async Task<(WebhookSecretView? Created, WebhookError? Error)> CreateAsync(Guid workspaceId, Guid actorId, WebhookInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (await CheckAsync(input, cancellationToken) is { } invalid)
        {
            return (null, invalid);
        }

        var limit = options.CurrentValue.MaxPerWorkspace;
        if (await db.Webhooks.CountAsync(w => w.WorkspaceId == workspaceId, cancellationToken) >= limit)
        {
            return (null, new WebhookError("name", l["A workspace can have at most {0} webhooks. Delete one you no longer use first.", limit]));
        }

        var secret = WebhookSignatures.NewSecret();
        var chosen = WebhookEvents.Normalize(input.Events);
        var webhook = new Webhook
        {
            WorkspaceId = workspaceId,
            Name = input.Name!.Trim(),
            Url = input.Url!.Trim(),
            Events = WebhookEvents.Join(chosen),
            Secret = secrets.Protect(secret),
            Enabled = input.Enabled,
            CreatedById = actorId,
            CreatedUtc = Now,
            UpdatedUtc = Now,
        };
        db.Webhooks.Add(webhook);
        events.Raise(new WebhookCreated(webhook.Id, webhook.Name, HostOf(webhook.Url), chosen) { WorkspaceId = workspaceId, ActorUserId = actorId });
        await db.SaveChangesAsync(cancellationToken);
        return (new WebhookSecretView(webhook.Id, webhook.Name, secret), null);
    }

    /// <summary>Changes a webhook; false for one of another workspace.</summary>
    public async Task<(bool Found, WebhookError? Error)> UpdateAsync(Guid workspaceId, Guid actorId, Guid webhookId, WebhookInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var webhook = await db.Webhooks.SingleOrDefaultAsync(w => w.WorkspaceId == workspaceId && w.Id == webhookId, cancellationToken);
        if (webhook is null)
        {
            return (false, null);
        }

        if (await CheckAsync(input, cancellationToken) is { } invalid)
        {
            return (true, invalid);
        }

        var changes = new Dictionary<string, string>();
        var name = input.Name!.Trim();
        if (name != webhook.Name)
        {
            changes["name"] = name;
            webhook.Name = name;
        }

        var url = input.Url!.Trim();
        if (url != webhook.Url)
        {
            changes["host"] = HostOf(url);
            webhook.Url = url;
        }

        var chosen = WebhookEvents.Join(WebhookEvents.Normalize(input.Events));
        if (chosen != webhook.Events)
        {
            changes["events"] = chosen;
            webhook.Events = chosen;
        }

        if (input.Enabled != webhook.Enabled)
        {
            changes["enabled"] = input.Enabled ? "true" : "false";
            webhook.Enabled = input.Enabled;
        }

        if (changes.Count > 0)
        {
            webhook.UpdatedUtc = Now;
            events.Raise(new WebhookChanged(webhook.Id, webhook.Name, changes) { WorkspaceId = workspaceId, ActorUserId = actorId });
            await db.SaveChangesAsync(cancellationToken);
        }

        return (true, null);
    }

    /// <summary>Deletes a webhook and its log; false for one of another workspace.</summary>
    public async Task<bool> DeleteAsync(Guid workspaceId, Guid actorId, Guid webhookId, CancellationToken cancellationToken)
    {
        var webhook = await db.Webhooks.SingleOrDefaultAsync(w => w.WorkspaceId == workspaceId && w.Id == webhookId, cancellationToken);
        if (webhook is null)
        {
            return false;
        }

        db.Webhooks.Remove(webhook);
        events.Raise(new WebhookDeleted(webhook.Id, webhook.Name) { WorkspaceId = workspaceId, ActorUserId = actorId });
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Gives a webhook a new signing key, shown once; the old one signs too for <see cref="PreviousSecretLifetime"/>.</summary>
    public async Task<WebhookSecretView?> RotateSecretAsync(Guid workspaceId, Guid actorId, Guid webhookId, CancellationToken cancellationToken)
    {
        var webhook = await db.Webhooks.SingleOrDefaultAsync(w => w.WorkspaceId == workspaceId && w.Id == webhookId, cancellationToken);
        if (webhook is null)
        {
            return null;
        }

        var secret = WebhookSignatures.NewSecret();
        webhook.PreviousSecret = webhook.Secret;
        webhook.PreviousSecretExpiresUtc = Now + PreviousSecretLifetime;
        webhook.Secret = secrets.Protect(secret);
        webhook.UpdatedUtc = Now;
        events.Raise(new WebhookSecretRotated(webhook.Id, webhook.Name) { WorkspaceId = workspaceId, ActorUserId = actorId });
        await db.SaveChangesAsync(cancellationToken);
        return new WebhookSecretView(webhook.Id, webhook.Name, secret);
    }

    /// <summary>Sends a test message (<c>ping</c>) at once, tried once, even to a webhook that is off. Null for one of another workspace.</summary>
    public async Task<Guid?> PingAsync(Guid workspaceId, Guid actorId, Guid webhookId, CancellationToken cancellationToken)
    {
        var webhook = await db.Webhooks.AsNoTracking().SingleOrDefaultAsync(w => w.WorkspaceId == workspaceId && w.Id == webhookId, cancellationToken);
        if (webhook is null)
        {
            return null;
        }

        var delivery = new WebhookDelivery
        {
            WebhookId = webhook.Id,
            WorkspaceId = workspaceId,
            Event = WebhookEvents.Ping,
            Payload = await payloads.PingAsync(workspaceId, actorId, webhook.Id, webhook.Name, cancellationToken),
            CreatedUtc = Now,
            NextAttemptUtc = Now,
        };
        db.WebhookDeliveries.Add(delivery);
        jobs.Enqueue(new DeliverWebhookJob(delivery.Id), workspaceId: delivery.WorkspaceId);
        await db.SaveChangesAsync(cancellationToken);
        return delivery.Id;
    }

    /// <summary>
    /// Tries a delivery that failed once more, at once, under the same <c>webhook-id</c> (so a receiver that has it already
    /// can tell). False when it is not a failed delivery of the workspace's webhook.
    /// </summary>
    public async Task<bool> RedeliverAsync(Guid workspaceId, Guid webhookId, Guid deliveryId, CancellationToken cancellationToken)
    {
        var delivery = await db.WebhookDeliveries.SingleOrDefaultAsync(
            d => d.WorkspaceId == workspaceId && d.WebhookId == webhookId && d.Id == deliveryId && d.Status == WebhookDeliveryStatus.Failed,
            cancellationToken);
        if (delivery is null)
        {
            return false;
        }

        delivery.Status = WebhookDeliveryStatus.Pending;
        delivery.NextAttemptUtc = Now;
        jobs.Enqueue(new DeliverWebhookJob(delivery.Id), workspaceId: delivery.WorkspaceId);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>A webhook's deliveries, newest first, made before <paramref name="beforeUtc"/> when given.</summary>
    public async Task<IReadOnlyList<WebhookDeliveryView>> DeliveriesAsync(Guid workspaceId, Guid webhookId, int take, DateTime? beforeUtc, CancellationToken cancellationToken)
    {
        var query = db.WebhookDeliveries.AsNoTracking().Where(d => d.WorkspaceId == workspaceId && d.WebhookId == webhookId);
        if (beforeUtc is { } before)
        {
            query = query.Where(d => d.CreatedUtc < before);
        }

        var rows = await query.OrderByDescending(d => d.CreatedUtc).ThenByDescending(d => d.Id).Take(Math.Clamp(take, 1, 100)).ToListAsync(cancellationToken);
        return [.. rows.Select(DeliveryView)];
    }

    private async Task<WebhookDeliveryView?> LastDeliveryAsync(Guid webhookId, CancellationToken cancellationToken)
    {
        var last = await db.WebhookDeliveries.AsNoTracking()
            .Where(d => d.WebhookId == webhookId)
            .OrderByDescending(d => d.CreatedUtc).ThenByDescending(d => d.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return last is null ? null : DeliveryView(last);
    }

    /// <summary>The first problem with <paramref name="input"/>, or null when it can be saved.</summary>
    private async Task<WebhookError?> CheckAsync(WebhookInput input, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > Webhook.NameMaxLength)
        {
            return new WebhookError("name", l["Give the webhook a name of at most {0} characters.", Webhook.NameMaxLength]);
        }

        var allowHttp = options.CurrentValue.AllowHttp;
        var text = input.Url?.Trim();
        if (string.IsNullOrEmpty(text)
            || text.Length > Webhook.UrlMaxLength
            || !Uri.TryCreate(text, UriKind.Absolute, out var url)
            || !(url.Scheme == Uri.UriSchemeHttps || (allowHttp && url.Scheme == Uri.UriSchemeHttp))
            || string.IsNullOrEmpty(url.Host))
        {
            return new WebhookError("url", allowHttp
                ? l["Enter the full address the events go to, starting with https:// or http://."]
                : l["Enter the full address the events go to, starting with https://."]);
        }

        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            return new WebhookError("url", l["Leave the user name and password out of the address: the signature proves the messages are from Nabu."]);
        }

        // Addresses and localhost are refused now; a name is looked up now and refused if every address it has is one
        // a webhook may not reach. A name that cannot be looked up yet is taken: every connection is checked again on
        // the address it is opened to, because DNS can change (ADR 0065).
        var host = url.IdnHost;
        var looksLocal = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
        var isLiteral = IPAddress.TryParse(host, out var literal);
        if ((isLiteral && !addresses.Allows(host, literal!))
            || (looksLocal && !addresses.AllowsPrivate(host))
            || (!isLiteral && !looksLocal && !addresses.AllowsPrivate(host)
                && await lookup.FindAsync(host, cancellationToken) is { Length: > 0 } found
                && !found.Any(a => addresses.Allows(host, a))))
        {
            return new WebhookError("url", l["Webhooks only go to public addresses. To reach a system on a private network, the server's operator must allow its host."]);
        }

        if (WebhookEvents.Normalize(input.Events).Count == 0)
        {
            return new WebhookError("events", l["Choose at least one event."]);
        }

        return null;
    }

    private static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;

    private static WebhookView View(Webhook webhook, string? createdBy, WebhookDeliveryView? last) => new(
        webhook.Id,
        webhook.Name,
        webhook.Url,
        WebhookEvents.Split(webhook.Events),
        webhook.Enabled,
        Utc(webhook.CreatedUtc),
        createdBy,
        Utc(webhook.UpdatedUtc),
        webhook.PreviousSecretExpiresUtc is { } expires ? Utc(expires) : null,
        last);

    private static WebhookDeliveryView DeliveryView(WebhookDelivery d) => new(
        d.Id,
        d.Event,
        d.Status,
        d.Attempts,
        Utc(d.CreatedUtc),
        d.LastAttemptUtc is { } attempted ? Utc(attempted) : null,
        d.NextAttemptUtc is { } next ? Utc(next) : null,
        d.ResponseStatus,
        d.Error,
        d.DurationMs,
        d.Payload);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
