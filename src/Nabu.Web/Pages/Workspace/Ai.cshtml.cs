using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Ai;
using Nabu.Infrastructure.Ai;
using Nabu.Infrastructure.Data;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// AI-01, AI-02 and AI-07 (ADR 0062): the workspace's AI settings, for Owners and Admins (the /Workspace folder
/// policy), at <c>/w/{slug}/ai</c>: AI on or off, the server's provider or the workspace's own (its key encrypted and
/// never shown again), a monthly token limit, a connection test, the usage of the last 30 days as a chart and a table,
/// the latest calls, and the workspace's own wording of the prompts. With AI off for the server the page does not
/// exist (404), as no AI control does.
/// </summary>
public sealed class AiModel(
    CurrentWorkspace current,
    AiSettingsService settings,
    AiPrompts prompts,
    AiGateway gateway,
    NabuDbContext db,
    IOptionsMonitor<AiOptions> options,
    TimeProvider time,
    IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>The days the usage chart covers.</summary>
    public const int ChartDays = 30;

    /// <summary>The calls the table lists.</summary>
    public const int RecentCalls = 50;

    [BindProperty]
    public AiForm Input { get; set; } = new();

    [BindProperty]
    public string? PromptName { get; set; }

    [BindProperty]
    public string? PromptText { get; set; }

    public AiOptions Server => options.CurrentValue;

    public AiSettingsView Saved { get; private set; } = null!;

    public AiStatus Status { get; private set; } = null!;

    public IReadOnlyList<AiUsageDay> Daily { get; private set; } = [];

    public IReadOnlyList<UsageRow> Recent { get; private set; } = [];

    /// <summary>Each prompt: the text in use (the workspace's own, or the server's), and whether it is the workspace's own.</summary>
    public IReadOnlyList<PromptRow> Prompts { get; private set; } = [];

    /// <summary>The chart's days as JSON for <c>ai-usage.js</c>: every day, with no gaps.</summary>
    public string ChartJson { get; private set; } = "[]";

    /// <summary>The chart's text alternative.</summary>
    public string ChartSummary { get; private set; } = string.Empty;

    public string? Message { get; private set; }

    public bool MessageIsError { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!Server.Enabled)
        {
            return NotFound();
        }

        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        await LoadAsync(session.WorkspaceId, cancellationToken);
        Input = AiForm.From(Saved);
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken cancellationToken)
    {
        if (!Server.Enabled)
        {
            return NotFound();
        }

        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var error = await settings.SaveAsync(session.WorkspaceId, session.UserId, Input.ToInput(), cancellationToken);
        if (error is not null)
        {
            ModelState.AddModelError(string.Empty, error);
            await LoadAsync(session.WorkspaceId, cancellationToken);
            return Page();
        }

        TempData["StatusMessage"] = l["AI settings saved."].Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken cancellationToken)
    {
        if (!Server.Enabled)
        {
            return NotFound();
        }

        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var error = await gateway.TestAsync(session.WorkspaceId, session.UserId, cancellationToken);
        await LoadAsync(session.WorkspaceId, cancellationToken);
        Input = AiForm.From(Saved);
        Message = error ?? l["The AI provider answered."];
        MessageIsError = error is not null;
        return Page();
    }

    public async Task<IActionResult> OnPostPromptAsync(bool reset, CancellationToken cancellationToken)
    {
        if (!Server.Enabled)
        {
            return NotFound();
        }

        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var error = PromptName is null
            ? l["Unknown prompt."].Value
            : await settings.SavePromptAsync(session.WorkspaceId, session.UserId, PromptName, reset ? null : PromptText, cancellationToken);
        if (error is not null)
        {
            ModelState.AddModelError(string.Empty, error);
            await LoadAsync(session.WorkspaceId, cancellationToken);
            Input = AiForm.From(Saved);
            return Page();
        }

        TempData["StatusMessage"] = reset ? l["The prompt is back to the server's."].Value : l["Prompt saved."].Value;
        return RedirectToPage(null, null, null, "prompt-" + PromptName);
    }

    private async Task LoadAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        Saved = await settings.GetAsync(workspaceId, cancellationToken);
        Status = await settings.StatusAsync(workspaceId, cancellationToken);
        Daily = await settings.DailyAsync(workspaceId, ChartDays, cancellationToken);
        var calls = await settings.RecentAsync(workspaceId, RecentCalls, cancellationToken);
        var userIds = calls.Where(c => c.UserId is not null).Select(c => c.UserId!.Value).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
        Recent = [.. calls.Select(c => new UsageRow(c, c.UserId is { } id ? names.GetValueOrDefault(id) : null))];

        var overrides = await settings.PromptOverridesAsync(workspaceId, cancellationToken);
        Prompts = [.. AiPrompts.Names.Select(name =>
        {
            var server = prompts.ForServer(name);
            return overrides.TryGetValue(name, out var own)
                ? new PromptRow(name, own.Template, true, own.BasedOnVersion < AiPrompts.Default(name).Version)
                : new PromptRow(name, Text(server), false, false);
        })];

        // One column a day, the days without calls included.
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var days = Enumerable.Range(0, ChartDays).Select(i => today.AddDays(i + 1 - ChartDays)).ToList();
        var byDay = Daily.GroupBy(d => d.Day).ToDictionary(g => g.Key, g => (Tokens: g.Sum(d => d.Tokens), Calls: g.Sum(d => d.Calls)));
        ChartJson = System.Text.Json.JsonSerializer.Serialize(
            days.Select(d => new { label = d.ToString("d MMM", CultureInfo.CurrentCulture), tokens = byDay.GetValueOrDefault(d).Tokens, calls = byDay.GetValueOrDefault(d).Calls }),
            System.Text.Json.JsonSerializerOptions.Web);
        var total = byDay.Values.Sum(v => v.Tokens);
        ChartSummary = l["{0} AI tokens used in the last {1} days.", total.ToString("N0", CultureInfo.CurrentCulture), ChartDays];
    }

    /// <summary>A template as a file holds it, so an admin can start from it.</summary>
    private static string Text(AiPromptTemplate template) =>
        $"version: {template.Version}\n[system]\n{template.System}\n[user]\n{template.User}";

    /// <summary>What a feature is called on the page.</summary>
    public string FeatureName(AiFeature feature) => feature switch
    {
        AiFeature.StepText => l["Step text"],
        AiFeature.TitleAndDescription => l["Title and description"],
        AiFeature.Tips => l["Tips and warnings"],
        AiFeature.ControlLabels => l["Control names"],
        AiFeature.Document => l["Documents"],
        AiFeature.ConnectionTest => l["Connection test"],
        _ => feature.ToString(),
    };

    /// <summary>What a prompt is for.</summary>
    public string PromptPurpose(string name) => name switch
    {
        AiPrompts.StepText => l["Improves the steps' text."],
        AiPrompts.GuideOverview => l["Writes a guide's title, description and summary."],
        AiPrompts.Tips => l["Suggests tips, warnings and prerequisites."],
        AiPrompts.ControlLabel => l["Names a control from part of a screenshot."],
        AiPrompts.Document => l["Writes a document page from guides."],
        _ => name,
    };

    public string ProviderName(AiProvider provider) => provider switch
    {
        AiProvider.OpenAiCompatible => l["OpenAI or compatible (Ollama, LM Studio, vLLM)"],
        AiProvider.AzureOpenAi => l["Azure OpenAI"],
        AiProvider.Anthropic => l["Anthropic"],
        _ => l["None"],
    };

    public sealed record UsageRow(AiUsage Call, string? PersonName);

    public sealed record PromptRow(string Name, string Text, bool Own, bool Outdated);
}

/// <summary>The workspace's AI settings form. The key field is always empty: a saved key is never sent back.</summary>
public sealed class AiForm
{
    public bool Enabled { get; set; }

    public bool UseOwnProvider { get; set; }

    public AiProvider Provider { get; set; }

    [System.ComponentModel.DataAnnotations.Display(Name = "Endpoint")]
    public string? Endpoint { get; set; }

    [System.ComponentModel.DataAnnotations.Display(Name = "Model")]
    public string? Model { get; set; }

    [System.ComponentModel.DataAnnotations.Display(Name = "Model for screenshots")]
    public string? VisionModel { get; set; }

    [System.ComponentModel.DataAnnotations.Display(Name = "API key")]
    public string? ApiKey { get; set; }

    public bool RemoveApiKey { get; set; }

    [System.ComponentModel.DataAnnotations.Display(Name = "Monthly token limit")]
    public long? MonthlyTokenLimit { get; set; }

    public static AiForm From(AiSettingsView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new()
        {
            Enabled = view.Enabled,
            UseOwnProvider = view.UseOwnProvider,
            Provider = view.Provider,
            Endpoint = view.Endpoint,
            Model = view.Model,
            VisionModel = view.VisionModel,
            MonthlyTokenLimit = view.MonthlyTokenLimit,
        };
    }

    public AiSettingsInput ToInput() => new(Enabled, UseOwnProvider, Provider, Endpoint, Model, VisionModel, ApiKey, RemoveApiKey, MonthlyTokenLimit);
}
