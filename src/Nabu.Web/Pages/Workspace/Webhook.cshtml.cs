using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Webhooks;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// EXT-03 and INT-08 (ADR 0065): one webhook of the workspace, for Owners and Admins, at
/// <c>/w/{slug}/webhooks/{id}</c>: change it or turn it off, send it a test (rate limited, <see cref="RateLimits.WebhookTest"/>),
/// give it a new signing key (shown once), delete it, and its log of the last 50 deliveries, where a failed one can be
/// sent again. A webhook of another workspace answers 404.
/// </summary>
[EnableRateLimiting(RateLimits.WebhookTest)]
public sealed class WebhookModel(CurrentWorkspace current, WebhookService webhooks, IStringLocalizer<SharedResource> l) : PageModel
{
    public const int LogSize = 50;

    [BindProperty]
    public WebhookForm Input { get; set; } = new();

    public WebhookView Webhook { get; private set; } = null!;

    public IReadOnlyList<WebhookDeliveryView> Deliveries { get; private set; } = [];

    /// <summary>The key just made, shown once.</summary>
    public WebhookSecretView? NewSecret { get; private set; }

    public string KeyKept => l["Copy it now: it is shown only this once. Nabu keeps it encrypted, to sign each message, and cannot show it again."];

    /// <summary>A message's body laid out to be read (it is sent compact).</summary>
    public static string Pretty(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return System.Text.Json.JsonSerializer.Serialize(document.RootElement, Indented);
        }
        catch (System.Text.Json.JsonException)
        {
            return json;
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<IActionResult> OnGetAsync(Guid webhookId, CancellationToken cancellationToken)
    {
        if (await LoadAsync(webhookId, cancellationToken) is { } refused)
        {
            return refused;
        }

        Input = new WebhookForm { Name = Webhook.Name, Url = Webhook.Url, Events = [.. Webhook.Events], Enabled = Webhook.Enabled };
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync(Guid webhookId, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var (found, error) = await webhooks.UpdateAsync(session.WorkspaceId, session.UserId, webhookId, Input.ToInput(), cancellationToken);
        if (!found)
        {
            return NotFound();
        }

        if (error is not null)
        {
            ModelState.AddModelError(WebhookForm.FieldOf(error.Field), error.Message);
            return await LoadAsync(webhookId, cancellationToken) ?? Page();
        }

        TempData["StatusMessage"] = l["Webhook saved."].Value;
        return RedirectToPage(new { webhookId });
    }

    public async Task<IActionResult> OnPostPingAsync(Guid webhookId, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        if (await webhooks.PingAsync(session.WorkspaceId, session.UserId, webhookId, cancellationToken) is null)
        {
            return NotFound();
        }

        TempData["StatusMessage"] = l["A test message is on its way. Refresh the page in a moment to see how it went."].Value;
        return RedirectToPage(new { webhookId });
    }

    public async Task<IActionResult> OnPostSecretAsync(Guid webhookId, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        if (await webhooks.RotateSecretAsync(session.WorkspaceId, session.UserId, webhookId, cancellationToken) is not { } rotated)
        {
            return NotFound();
        }

        NewSecret = rotated;
        var refused = await LoadAsync(webhookId, cancellationToken);
        Input = new WebhookForm { Name = Webhook.Name, Url = Webhook.Url, Events = [.. Webhook.Events], Enabled = Webhook.Enabled };

        // The key is in this response only.
        Response.Headers.CacheControl = "no-store";
        return refused ?? Page();
    }

    public async Task<IActionResult> OnPostRedeliverAsync(Guid webhookId, Guid deliveryId, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        if (!await webhooks.RedeliverAsync(session.WorkspaceId, webhookId, deliveryId, cancellationToken))
        {
            return NotFound();
        }

        TempData["StatusMessage"] = l["The message is being sent again."].Value;
        return RedirectToPage(new { webhookId });
    }

    public async Task<IActionResult> OnPostDeleteAsync(Guid webhookId, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        if (!await webhooks.DeleteAsync(session.WorkspaceId, session.UserId, webhookId, cancellationToken))
        {
            return NotFound();
        }

        TempData["StatusMessage"] = l["The webhook is deleted, with its log. Nothing more is sent to it."].Value;
        return RedirectToPage("/Workspace/Webhooks");
    }

    /// <summary>Loads the webhook and its log; the answer to give instead when the caller may not or it does not exist.</summary>
    private async Task<IActionResult?> LoadAsync(Guid webhookId, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        if (await webhooks.GetAsync(session.WorkspaceId, webhookId, cancellationToken) is not { } webhook)
        {
            return NotFound();
        }

        Webhook = webhook;
        Deliveries = await webhooks.DeliveriesAsync(session.WorkspaceId, webhookId, LogSize, null, cancellationToken);
        return null;
    }
}
