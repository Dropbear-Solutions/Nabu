using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Nabu.Core.Webhooks;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Webhooks;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// EXT-03 and INT-08 (ADR 0065): the webhooks of the request's workspace, for its Owners and Admins, as on the
/// Webhooks page; tokens need the <c>workspace:admin</c> scope. A webhook's signing key is in the answer that makes it
/// and in the one that gives it a new key, and nowhere else. A webhook of another workspace answers 404.
/// </summary>
internal static class WebhookEndpoints
{
    public static RouteGroupBuilder MapWebhookEndpoints(this RouteGroupBuilder api)
    {
        var webhooks = api.MapGroup("/workspace/webhooks").WithTags("Webhooks").RequireAuthorization(Policies.WorkspaceAdmin);
        webhooks.MapGet("/", ListAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("ListWebhooks")
            .WithSummary("The workspace's webhooks, each with the events it receives and its last delivery.");
        webhooks.MapPost("/", CreateAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("CreateWebhook")
            .WithSummary("Makes a webhook with a name, an https address and the events it receives (guide.created, guide.updated, guide.published, guide.deleted, page.created, page.updated, page.published, page.deleted, comment.added); 201 with its signing key (whsec_...), which is not shown again. Audited.");
        webhooks.MapGet("/{webhookId:guid}", GetAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("GetWebhook")
            .WithSummary("One webhook, with its last delivery.");
        webhooks.MapPatch("/{webhookId:guid}", UpdateAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("UpdateWebhook")
            .WithSummary("Changes a webhook's name, address, events or whether it is on; fields left out stay as they are. A webhook turned off sends nothing, and its waiting retries stop. Audited.");
        webhooks.MapDelete("/{webhookId:guid}", DeleteAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("DeleteWebhook")
            .WithSummary("Deletes a webhook and its log. Audited.");
        webhooks.MapPost("/{webhookId:guid}/secret", RotateSecretAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("RotateWebhookSecret")
            .WithSummary("Gives a webhook a new signing key, in the answer only; for 24 hours messages carry signatures with both keys. Audited.");
        webhooks.MapPost("/{webhookId:guid}/ping", PingAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .RequireRateLimiting(RateLimits.WebhookTest)
            .WithName("PingWebhook")
            .WithSummary("Sends the webhook a test message (type ping) at once, tried once, even when it is off; 202 with the delivery to look for in its log. Limited to 10 per person per 10 minutes.");
        webhooks.MapGet("/{webhookId:guid}/deliveries", DeliveriesAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("ListWebhookDeliveries")
            .WithSummary("The webhook's log, newest first: each event sent, its tries, the last answer's status or why it failed, when it is tried next, and the body sent. take (at most 100, 20 by default) and before (a createdUtc) page through it. Kept for 30 days.");
        webhooks.MapPost("/{webhookId:guid}/deliveries/{deliveryId:guid}/redeliver", RedeliverAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("RedeliverWebhookDelivery")
            .WithSummary("Tries a failed delivery once more, at once, with the same webhook-id (202).");
        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<WebhookResponse>>, ForbidHttpResult>> ListAsync(
        CurrentWorkspace current, WebhookService webhooks, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var list = await webhooks.ListAsync(session.WorkspaceId, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<WebhookResponse>>([.. list.Select(WebhookResponse.From)]);
    }

    private static async Task<Results<Ok<WebhookResponse>, NotFound, ForbidHttpResult>> GetAsync(
        Guid webhookId, CurrentWorkspace current, WebhookService webhooks, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        return await webhooks.GetAsync(session.WorkspaceId, webhookId, cancellationToken) is { } webhook
            ? TypedResults.Ok(WebhookResponse.From(webhook))
            : TypedResults.NotFound();
    }

    private static async Task<Results<Created<CreatedWebhookResponse>, ValidationProblem, ForbidHttpResult>> CreateAsync(
        WebhookRequest request, CurrentWorkspace current, WebhookService webhooks, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var (created, error) = await webhooks.CreateAsync(
            session.WorkspaceId, session.UserId, new WebhookInput(request.Name, request.Url, request.Events, request.Enabled ?? true), cancellationToken);
        if (created is null)
        {
            return Invalid(error!);
        }

        var webhook = await webhooks.GetAsync(session.WorkspaceId, created.WebhookId, cancellationToken);
        return TypedResults.Created($"/api/v1/workspace/webhooks/{created.WebhookId}", new CreatedWebhookResponse(WebhookResponse.From(webhook!), created.Secret));
    }

    private static async Task<Results<Ok<WebhookResponse>, NotFound, ValidationProblem, ForbidHttpResult>> UpdateAsync(
        Guid webhookId, WebhookRequest request, CurrentWorkspace current, WebhookService webhooks, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (await webhooks.GetAsync(session.WorkspaceId, webhookId, cancellationToken) is not { } existing)
        {
            return TypedResults.NotFound();
        }

        var input = new WebhookInput(
            request.Name ?? existing.Name,
            request.Url ?? existing.Url,
            request.Events ?? [.. existing.Events],
            request.Enabled ?? existing.Enabled);
        var (found, error) = await webhooks.UpdateAsync(session.WorkspaceId, session.UserId, webhookId, input, cancellationToken);
        if (!found)
        {
            return TypedResults.NotFound();
        }

        return error is not null
            ? Invalid(error)
            : TypedResults.Ok(WebhookResponse.From((await webhooks.GetAsync(session.WorkspaceId, webhookId, cancellationToken))!));
    }

    private static async Task<Results<NoContent, NotFound, ForbidHttpResult>> DeleteAsync(
        Guid webhookId, CurrentWorkspace current, WebhookService webhooks, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        return await webhooks.DeleteAsync(session.WorkspaceId, session.UserId, webhookId, cancellationToken) ? TypedResults.NoContent() : TypedResults.NotFound();
    }

    private static async Task<Results<Ok<WebhookSecretResponse>, NotFound, ForbidHttpResult>> RotateSecretAsync(
        Guid webhookId, CurrentWorkspace current, WebhookService webhooks, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (await webhooks.RotateSecretAsync(session.WorkspaceId, session.UserId, webhookId, cancellationToken) is not { } rotated)
        {
            return TypedResults.NotFound();
        }

        var webhook = await webhooks.GetAsync(session.WorkspaceId, webhookId, cancellationToken);
        return TypedResults.Ok(new WebhookSecretResponse(rotated.Secret, webhook!.PreviousSecretExpiresUtc!.Value));
    }

    private static async Task<Results<Accepted<PingResponse>, NotFound, ForbidHttpResult>> PingAsync(
        Guid webhookId, CurrentWorkspace current, WebhookService webhooks, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        return await webhooks.PingAsync(session.WorkspaceId, session.UserId, webhookId, cancellationToken) is { } deliveryId
            ? TypedResults.Accepted($"/api/v1/workspace/webhooks/{webhookId}/deliveries", new PingResponse(deliveryId))
            : TypedResults.NotFound();
    }

    private static async Task<Results<Ok<IReadOnlyList<DeliveryResponse>>, NotFound, ForbidHttpResult>> DeliveriesAsync(
        Guid webhookId, int? take, DateTime? before, CurrentWorkspace current, WebhookService webhooks, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        if (await webhooks.GetAsync(session.WorkspaceId, webhookId, cancellationToken) is null)
        {
            return TypedResults.NotFound();
        }

        var beforeUtc = before is { } b ? (b.Kind == DateTimeKind.Local ? b.ToUniversalTime() : DateTime.SpecifyKind(b, DateTimeKind.Utc)) : (DateTime?)null;
        var list = await webhooks.DeliveriesAsync(session.WorkspaceId, webhookId, take ?? 20, beforeUtc, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<DeliveryResponse>>([.. list.Select(DeliveryResponse.From)]);
    }

    private static async Task<Results<Accepted, NotFound, ForbidHttpResult>> RedeliverAsync(
        Guid webhookId, Guid deliveryId, CurrentWorkspace current, WebhookService webhooks, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        return await webhooks.RedeliverAsync(session.WorkspaceId, webhookId, deliveryId, cancellationToken)
            ? TypedResults.Accepted($"/api/v1/workspace/webhooks/{webhookId}/deliveries")
            : TypedResults.NotFound();
    }

    private static ValidationProblem Invalid(WebhookError error) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [error.Field] = [error.Message] }, title: error.Message);
}

/// <summary>A webhook to make, or the fields to change (those left out stay as they are).</summary>
internal sealed record WebhookRequest(string? Name, string? Url, IReadOnlyList<string?>? Events, bool? Enabled);

internal sealed record WebhookResponse(
    Guid Id,
    string Name,
    string Url,
    IReadOnlyList<string> Events,
    bool Enabled,
    DateTime CreatedUtc,
    string? CreatedBy,
    DateTime UpdatedUtc,
    DeliveryResponse? LastDelivery)
{
    public static WebhookResponse From(WebhookView view) => new(
        view.Id,
        view.Name,
        view.Url,
        view.Events,
        view.Enabled,
        view.CreatedUtc,
        view.CreatedBy,
        view.UpdatedUtc,
        view.LastDelivery is { } last ? DeliveryResponse.From(last) : null);
}

/// <summary>A new webhook with its signing key, which is not shown again.</summary>
internal sealed record CreatedWebhookResponse(WebhookResponse Webhook, string Secret);

/// <summary>The new signing key, and until when the old one signs too.</summary>
internal sealed record WebhookSecretResponse(string Secret, DateTime PreviousSecretExpiresUtc);

internal sealed record PingResponse(Guid DeliveryId);

/// <summary>One delivery: <c>status</c> is Pending, Succeeded or Failed; <c>error</c> one of the codes of ADR 0065.</summary>
internal sealed record DeliveryResponse(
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
    JsonElement Payload)
{
    public static DeliveryResponse From(WebhookDeliveryView view)
    {
        using var payload = JsonDocument.Parse(view.Payload);
        return new(
            view.Id,
            view.Event,
            view.Status,
            view.Attempts,
            view.CreatedUtc,
            view.LastAttemptUtc,
            view.NextAttemptUtc,
            view.ResponseStatus,
            view.Error,
            view.DurationMs,
            payload.RootElement.Clone());
    }
}
