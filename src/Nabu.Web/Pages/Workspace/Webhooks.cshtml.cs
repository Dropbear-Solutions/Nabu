using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Core.Webhooks;
using Nabu.Infrastructure.Webhooks;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// EXT-03 and INT-08 (ADR 0065): the workspace's webhooks, for Owners and Admins (the /Workspace folder policy), at
/// <c>/w/{slug}/webhooks</c>: each with its address, events, whether it is on and its last delivery, and a form to make
/// one. A new webhook's signing key is shown once, in the answer to the form.
/// </summary>
public sealed class WebhooksModel(CurrentWorkspace current, WebhookService webhooks, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public WebhookForm Input { get; set; } = new();

    public IReadOnlyList<WebhookView> Webhooks { get; private set; } = [];

    /// <summary>The webhook just made, with its key, shown once.</summary>
    public WebhookSecretView? Created { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken))
        {
            return Forbid();
        }

        Input.Events = [.. WebhookEvents.All];
        return Page();
    }

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var (created, error) = await webhooks.CreateAsync(session.WorkspaceId, session.UserId, Input.ToInput(), cancellationToken);
        if (created is null)
        {
            ModelState.AddModelError(WebhookForm.FieldOf(error!.Field), error.Message);
        }
        else
        {
            Created = created;
            ModelState.Clear();
            Input = new WebhookForm { Events = [.. WebhookEvents.All] };
        }

        await LoadAsync(cancellationToken);

        // The key is in this response only.
        Response.Headers.CacheControl = "no-store";
        return Page();
    }

    private async Task<bool> LoadAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return false;
        }

        Webhooks = await webhooks.ListAsync(session.WorkspaceId, cancellationToken);
        return true;
    }

    /// <summary>The note under a webhook's key: what Nabu keeps, and how receivers check messages.</summary>
    public string KeyKept => l["Copy it now: it is shown only this once. Nabu keeps it encrypted, to sign each message, and cannot show it again."];
}

/// <summary>A webhook's fields on its pages.</summary>
public sealed class WebhookForm
{
    [System.ComponentModel.DataAnnotations.Display(Name = "Name")]
    public string? Name { get; set; }

    [System.ComponentModel.DataAnnotations.Display(Name = "Address")]
    public string? Url { get; set; }

    public List<string> Events { get; set; } = [];

    [System.ComponentModel.DataAnnotations.Display(Name = "Send events")]
    public bool Enabled { get; set; } = true;

    public WebhookInput ToInput() => new(Name, Url, Events, Enabled);

    /// <summary>The form field a refusal of the service is about.</summary>
    public static string FieldOf(string field) => field switch
    {
        "name" => "Input.Name",
        "url" => "Input.Url",
        "events" => "Input.Events",
        _ => string.Empty,
    };
}
