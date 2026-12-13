using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Ai;
using Nabu.Core.Events;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Ai;

/// <summary>Why AI cannot be used in a workspace right now.</summary>
public enum AiOffReason
{
    /// <summary>It can.</summary>
    None,

    /// <summary>The server does not allow AI (<c>AI:Enabled</c> is false).</summary>
    ServerOff,

    /// <summary>The workspace's Owners and Admins have not turned it on.</summary>
    WorkspaceOff,

    /// <summary>Neither the workspace nor the server has a provider set up.</summary>
    NoProvider,

    /// <summary>The workspace has used its tokens for this month.</summary>
    LimitReached,
}

/// <summary>AI-07: whether a workspace can use AI now, and how much of its monthly allowance is left.</summary>
public sealed record AiStatus(AiOffReason Off, long TokensUsed, long TokenLimit, DateTime ResetsUtc)
{
    public bool Available => Off == AiOffReason.None;

    /// <summary>Whether people see AI controls: AI is on for the workspace (even when this month's tokens are used up).</summary>
    public bool Visible => Off is AiOffReason.None or AiOffReason.LimitReached;
}

/// <summary>A workspace's AI settings as its settings page shows them: the key is never sent back, only whether there is one.</summary>
public sealed record AiSettingsView(
    bool Enabled,
    bool UseOwnProvider,
    AiProvider Provider,
    string? Endpoint,
    string? Model,
    string? VisionModel,
    bool HasApiKey,
    long? MonthlyTokenLimit);

/// <summary>A change to a workspace's AI settings. A null <see cref="ApiKey"/> keeps the saved key; <see cref="RemoveApiKey"/> forgets it.</summary>
public sealed record AiSettingsInput(
    bool Enabled,
    bool UseOwnProvider,
    AiProvider Provider,
    string? Endpoint,
    string? Model,
    string? VisionModel,
    string? ApiKey,
    bool RemoveApiKey,
    long? MonthlyTokenLimit);

/// <summary>AI-07: tokens used on one day, by feature.</summary>
public sealed record AiUsageDay(DateOnly Day, AiFeature Feature, long Tokens, int Calls);

/// <summary>
/// AI-01 and AI-07 (ADR 0062): a workspace's AI settings, its provider, and its monthly token allowance. Keys are kept
/// encrypted with Data Protection and never shown again.
/// </summary>
public sealed class AiSettingsService(
    NabuDbContext db,
    IOptionsMonitor<AiOptions> options,
    IDataProtectionProvider dataProtection,
    IDomainEvents events,
    TimeProvider time,
    IStringLocalizer l)
{
    private const string ProtectionPurpose = "Nabu.Ai.ApiKeys.v1";

    private IDataProtector Protector => dataProtection.CreateProtector(ProtectionPurpose);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The first moment of this calendar month, UTC: tokens are counted from here.</summary>
    public DateTime MonthStartUtc => new(Now.Year, Now.Month, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<AiStatus> StatusAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var server = options.CurrentValue;
        var resets = MonthStartUtc.AddMonths(1);
        if (!server.Enabled)
        {
            return new AiStatus(AiOffReason.ServerOff, 0, 0, resets);
        }

        var settings = await db.WorkspaceAiSettings.AsNoTracking().SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId, cancellationToken);
        var limit = Limit(server, settings);
        if (settings is not { Enabled: true })
        {
            return new AiStatus(AiOffReason.WorkspaceOff, 0, limit, resets);
        }

        if (Connection(server, settings) is null)
        {
            return new AiStatus(AiOffReason.NoProvider, 0, limit, resets);
        }

        var used = await UsedAsync(workspaceId, cancellationToken);
        return new AiStatus(used >= limit ? AiOffReason.LimitReached : AiOffReason.None, used, limit, resets);
    }

    /// <summary>The provider a workspace uses now, with its key; null when it has none.</summary>
    public async Task<AiConnection?> ConnectionAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var settings = await db.WorkspaceAiSettings.AsNoTracking().SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId, cancellationToken);
        return Connection(options.CurrentValue, settings);
    }

    public async Task<AiSettingsView> GetAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var settings = await db.WorkspaceAiSettings.AsNoTracking().SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId, cancellationToken);
        return settings is null
            ? new AiSettingsView(false, false, AiProvider.None, null, null, null, false, null)
            : new AiSettingsView(settings.Enabled, settings.UseOwnProvider, settings.Provider, settings.Endpoint, settings.Model, settings.VisionModel, settings.ProtectedApiKey is not null, settings.MonthlyTokenLimit);
    }

    /// <summary>Saves a workspace's AI settings; the error, or null. The change is audited, the key never.</summary>
    public async Task<string?> SaveAsync(Guid workspaceId, Guid actorId, AiSettingsInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var server = options.CurrentValue;
        if (!server.Enabled)
        {
            return l["AI is turned off on this server."];
        }

        if (input.UseOwnProvider && !server.AllowWorkspaceProviders)
        {
            return l["This server does not let workspaces use a provider of their own."];
        }

        if (!Enum.IsDefined(input.Provider))
        {
            return l["Choose a provider."];
        }

        if (input.MonthlyTokenLimit is { } wanted && (wanted < 0 || wanted > server.MonthlyTokenLimitPerWorkspace))
        {
            return l["The monthly limit must be between 0 and {0} tokens, the most this server allows.", server.MonthlyTokenLimitPerWorkspace];
        }

        var endpoint = Clean(input.Endpoint, WorkspaceAiSettings.EndpointMaxLength);
        var model = Clean(input.Model, WorkspaceAiSettings.ModelMaxLength);
        var vision = Clean(input.VisionModel, WorkspaceAiSettings.ModelMaxLength);
        var settings = await db.WorkspaceAiSettings.SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId, cancellationToken);
        var isNew = settings is null;
        settings ??= new WorkspaceAiSettings { WorkspaceId = workspaceId };
        var before = isNew ? null : new { settings.Enabled, settings.UseOwnProvider, settings.Provider, settings.Endpoint, settings.Model, settings.VisionModel, settings.MonthlyTokenLimit, HasKey = settings.ProtectedApiKey is not null };

        var protectedKey = input.RemoveApiKey ? null
            : !string.IsNullOrWhiteSpace(input.ApiKey) ? Protector.Protect(input.ApiKey.Trim())
            : settings.ProtectedApiKey;
        if (input.UseOwnProvider)
        {
            var key = !string.IsNullOrWhiteSpace(input.ApiKey) ? input.ApiKey.Trim() : protectedKey is null ? null : Unprotect(protectedKey);
            if (input.Provider == AiProvider.None || AiConnection.Check(input.Provider, endpoint, model, key) is not null)
            {
                return input.Provider switch
                {
                    AiProvider.None => l["Choose a provider."],
                    _ when string.IsNullOrWhiteSpace(model) => l["Enter the model's name."],
                    AiProvider.AzureOpenAi when string.IsNullOrWhiteSpace(endpoint) => l["Enter the address of the Azure OpenAI resource."],
                    _ when !string.IsNullOrWhiteSpace(endpoint) && AiConnection.Check(input.Provider, endpoint, model, "key") is not null => l["Enter the endpoint as an http:// or https:// address."],
                    AiProvider.OpenAiCompatible => l["Enter an API key, or the endpoint of a server such as Ollama that needs none."],
                    _ => l["Enter the API key."],
                };
            }
        }

        settings.Enabled = input.Enabled;
        settings.UseOwnProvider = input.UseOwnProvider;
        settings.Provider = input.Provider;
        settings.Endpoint = endpoint;
        settings.Model = model;
        settings.VisionModel = vision;
        settings.ProtectedApiKey = protectedKey;
        settings.MonthlyTokenLimit = input.MonthlyTokenLimit;
        settings.UpdatedUtc = Now;
        settings.UpdatedByUserId = actorId;
        if (isNew)
        {
            db.WorkspaceAiSettings.Add(settings);
        }

        var changes = new Dictionary<string, string>();
        void Note(string name, object? old, object? now)
        {
            if (!Equals(old, now))
            {
                changes[name] = now?.ToString() ?? "none";
            }
        }

        Note("ai.enabled", before?.Enabled, settings.Enabled);
        Note("ai.ownProvider", before?.UseOwnProvider, settings.UseOwnProvider);
        Note("ai.provider", before?.Provider, settings.Provider);
        Note("ai.endpoint", before?.Endpoint, settings.Endpoint);
        Note("ai.model", before?.Model, settings.Model);
        Note("ai.visionModel", before?.VisionModel, settings.VisionModel);
        Note("ai.monthlyTokenLimit", before?.MonthlyTokenLimit, settings.MonthlyTokenLimit);
        if (!string.IsNullOrWhiteSpace(input.ApiKey) || (before?.HasKey ?? false) != (protectedKey is not null))
        {
            // That the key changed, never the key.
            changes["ai.apiKey"] = protectedKey is null ? "removed" : "replaced";
        }

        if (changes.Count > 0)
        {
            events.Raise(new WorkspaceSettingsChanged(changes) { WorkspaceId = workspaceId, ActorUserId = actorId });
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>AI-07: tokens used this month.</summary>
    public async Task<long> UsedAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var since = MonthStartUtc;
        return await db.AiUsage.Where(u => u.WorkspaceId == workspaceId && u.CreatedUtc >= since)
            .SumAsync(u => (long?)(u.InputTokens + u.OutputTokens), cancellationToken) ?? 0;
    }

    /// <summary>AI-07: the tokens used on each of the last <paramref name="days"/> days, by feature, for the chart.</summary>
    public async Task<IReadOnlyList<AiUsageDay>> DailyAsync(Guid workspaceId, int days, CancellationToken cancellationToken)
    {
        var since = Now.Date.AddDays(1 - days);
        var rows = await db.AiUsage.AsNoTracking()
            .Where(u => u.WorkspaceId == workspaceId && u.CreatedUtc >= since)
            .GroupBy(u => new { u.CreatedUtc.Date, u.Feature })
            .Select(g => new { g.Key.Date, g.Key.Feature, Tokens = g.Sum(u => u.InputTokens + u.OutputTokens), Calls = g.Count() })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(r => new AiUsageDay(DateOnly.FromDateTime(r.Date), r.Feature, r.Tokens, r.Calls)).OrderBy(r => r.Day).ThenBy(r => r.Feature)];
    }

    /// <summary>AI-07: the latest calls, newest first, for the usage table.</summary>
    public async Task<IReadOnlyList<AiUsage>> RecentAsync(Guid workspaceId, int count, CancellationToken cancellationToken) =>
        await db.AiUsage.AsNoTracking().Where(u => u.WorkspaceId == workspaceId).OrderByDescending(u => u.Id).Take(count).ToListAsync(cancellationToken);

    /// <summary>AI-02: saves a workspace's own wording of a prompt template, or (with null) goes back to the server's.</summary>
    public async Task<string?> SavePromptAsync(Guid workspaceId, Guid actorId, string name, string? template, CancellationToken cancellationToken)
    {
        if (!AiPrompts.Names.Contains(name))
        {
            return l["Unknown prompt."];
        }

        var existing = await db.AiPromptOverrides.SingleOrDefaultAsync(o => o.WorkspaceId == workspaceId && o.Name == name, cancellationToken);
        if (string.IsNullOrWhiteSpace(template))
        {
            if (existing is not null)
            {
                db.AiPromptOverrides.Remove(existing);
                events.Raise(new WorkspaceSettingsChanged(new Dictionary<string, string> { ["ai.prompt." + name] = "default" }) { WorkspaceId = workspaceId, ActorUserId = actorId });
                await db.SaveChangesAsync(cancellationToken);
            }

            return null;
        }

        if (template.Length > AiPromptOverride.TemplateMaxLength)
        {
            return l["The prompt can be at most {0} characters long.", AiPromptOverride.TemplateMaxLength];
        }

        if (AiPrompts.Parse(name, template, AiPromptSource.Workspace, 0) is null)
        {
            return l["The prompt needs a [system] part and a [user] part, each on a line of its own."];
        }

        if (existing is null)
        {
            existing = new AiPromptOverride { WorkspaceId = workspaceId, Name = name };
            db.AiPromptOverrides.Add(existing);
        }

        existing.Template = template.Replace("\r\n", "\n", StringComparison.Ordinal);
        existing.BasedOnVersion = AiPrompts.Default(name).Version;
        existing.UpdatedUtc = Now;
        existing.UpdatedByUserId = actorId;
        events.Raise(new WorkspaceSettingsChanged(new Dictionary<string, string> { ["ai.prompt." + name] = "workspace" }) { WorkspaceId = workspaceId, ActorUserId = actorId });
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>The workspace's own prompt templates, by name.</summary>
    public async Task<IReadOnlyDictionary<string, AiPromptOverride>> PromptOverridesAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        await db.AiPromptOverrides.AsNoTracking().Where(o => o.WorkspaceId == workspaceId).ToDictionaryAsync(o => o.Name, StringComparer.Ordinal, cancellationToken);

    private static long Limit(AiOptions server, WorkspaceAiSettings? settings) =>
        settings?.MonthlyTokenLimit is { } own ? Math.Min(own, server.MonthlyTokenLimitPerWorkspace) : server.MonthlyTokenLimitPerWorkspace;

    private AiConnection? Connection(AiOptions server, WorkspaceAiSettings? settings)
    {
        if (settings is { UseOwnProvider: true } && server.AllowWorkspaceProviders)
        {
            var key = settings.ProtectedApiKey is null ? null : Unprotect(settings.ProtectedApiKey);
            return settings.Provider != AiProvider.None && AiConnection.Check(settings.Provider, settings.Endpoint, settings.Model, key) is null
                ? new AiConnection(settings.Provider, settings.Endpoint, settings.Model!, settings.VisionModel, key, WorkspaceOwned: true)
                : null;
        }

        var own = server.Default;
        return own.Provider != AiProvider.None && AiConnection.Check(own.Provider, own.Endpoint, own.Model, own.ApiKey) is null
            ? new AiConnection(own.Provider, own.Endpoint, own.Model!, own.VisionModel, own.ApiKey, WorkspaceOwned: false)
            : null;
    }

    private string? Unprotect(string value)
    {
        try
        {
            return Protector.Unprotect(value);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // The key ring that encrypted it is gone (a restore without the keys): the key must be entered again.
            return null;
        }
    }

    private static string? Clean(string? value, int max)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length > max ? trimmed[..max] : trimmed;
    }
}
