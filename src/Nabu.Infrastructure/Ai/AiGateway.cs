using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Ai;
using Nabu.Core.Common;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Ai;

/// <summary>
/// One question to the AI: which workspace and person, what for, which prompt template, the values for its
/// placeholders (masked text only, AI-08) and any pictures (flattened only, AI-08).
/// </summary>
public sealed record AiAsk(Guid WorkspaceId, Guid? UserId, AiFeature Feature, string Prompt, IReadOnlyDictionary<string, AiText> Values, IReadOnlyList<AiImage> Images);

/// <summary>The AI's answer, read and checked; or why there is none.</summary>
public sealed record AiAnswer<T>(T? Value, string? Error, AiStatus? Status)
    where T : class
{
    public bool Succeeded => Value is not null;
}

/// <summary>
/// AI-01, AI-07 and AI-08 (ADR 0062): the only way Nabu talks to an AI provider. It
/// <list type="bullet">
/// <item>refuses when AI is off for the server or the workspace, or its tokens for the month are used up (AI-07);</item>
/// <item>takes only <see cref="AiText"/> (masked) and <see cref="AiImage"/> (flattened), and masks the whole prompt once
/// more with the workspace's detectors before it leaves (AI-08);</item>
/// <item>asks for JSON in the shape of the answer's type (a JSON schema), reads and checks it, and asks once more
/// if it cannot be used;</item>
/// <item>writes every call, failed or not, to the usage table (AI-07).</item>
/// </list>
/// </summary>
public sealed partial class AiGateway(
    AiSettingsService settings,
    AiPrompts prompts,
    AiInputs inputs,
    IAiClientFactory clients,
    NabuDbContext db,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<AiGateway> logger)
{
    /// <summary>The most the AI may write in one answer.</summary>
    public const int MaxOutputTokens = 8000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };

    /// <summary>
    /// The message for a workspace that cannot use AI now, in the current culture. L10N-06 (ADR 0080): the day AI comes
    /// back is the day in <paramref name="timeZone"/> (the person's; UTC when null), as the workspace's AI page shows it.
    /// </summary>
    public string Unavailable(AiStatus status, string? timeZone)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.Off switch
        {
            AiOffReason.LimitReached => l["This workspace has used its AI allowance for this month. AI is off until {0}.", LocalDates.Medium(status.ResetsUtc, timeZone)].Value,
            AiOffReason.NoProvider => l["AI is on, but no AI provider is set up. An admin can set one up in the workspace's AI settings."].Value,
            _ => l["AI is turned off for this workspace."].Value,
        };
    }

    /// <summary>L10N-06: the time zone of the person who asked, if a person asked.</summary>
    private async Task<string?> TimeZoneOfAsync(Guid? userId, CancellationToken cancellationToken) =>
        userId is { } id ? await db.Users.Where(u => u.Id == id).Select(u => u.TimeZone).SingleOrDefaultAsync(cancellationToken) : null;

    public async Task<AiAnswer<T>> AskAsync<T>(AiAsk ask, Func<T, string?> check, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(ask);
        ArgumentNullException.ThrowIfNull(check);
        var status = await settings.StatusAsync(ask.WorkspaceId, cancellationToken);
        if (!status.Available || await settings.ConnectionAsync(ask.WorkspaceId, cancellationToken) is not { } connection)
        {
            return new AiAnswer<T>(null, Unavailable(status, await TimeZoneOfAsync(ask.UserId, cancellationToken)), status);
        }

        // AI-08: the values are masked already; the whole prompt is masked once more, in case a workspace's own
        // template or a value Nabu wrote itself carries something the detectors would catch.
        var template = await prompts.ForWorkspaceAsync(ask.WorkspaceId, ask.Prompt, cancellationToken);
        var masker = await inputs.MaskerAsync(ask.WorkspaceId, cancellationToken);
        var system = masker.Text(AiPrompts.Fill(template.System, ask.Values)).Value;
        var user = masker.Text(AiPrompts.Fill(template.User, ask.Values)).Value;

        List<AIContent> content = [new TextContent(user)];
        content.AddRange(ask.Images.Select(i => new DataContent(i.Data, AiImage.MediaType)));
        List<ChatMessage> messages = [new(ChatRole.System, system), new(ChatRole.User, content)];
        var model = ask.Images.Count > 0 ? connection.ImageModel : connection.Model;
        var options = new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(AIJsonUtilities.CreateJsonSchema(typeof(T), serializerOptions: Json), typeof(T).Name),
            MaxOutputTokens = MaxOutputTokens,
        };

        using var client = clients.Create(connection, model);
        string? problem = null;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var watch = Stopwatch.StartNew();
            ChatResponse response;
            try
            {
                response = await client.GetResponseAsync(messages, options, cancellationToken);
            }
#pragma warning disable CA1031 // Whatever the provider throws, the person gets a message and the call is counted.
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                await RecordAsync(ask.WorkspaceId, ask.UserId, ask.Feature, connection, model, template.Label, null, watch, succeeded: false, cancellationToken);
                LogCallFailed(ex, ask.Feature, connection.Provider, ask.WorkspaceId);
                return new AiAnswer<T>(null, l["The AI service did not answer. Try again later, or ask an admin to check the workspace's AI settings."], status);
            }

            var value = Read<T>(response.Text, out problem);
            if (value is not null)
            {
                problem = check(value);
            }

            await RecordAsync(ask.WorkspaceId, ask.UserId, ask.Feature, connection, model, template.Label, response.Usage, watch, succeeded: value is not null && problem is null, cancellationToken);
            if (value is not null && problem is null)
            {
                return new AiAnswer<T>(value, null, status);
            }

            LogUnusableAnswer(ask.Feature, attempt, problem);
            messages.AddRange(response.Messages);
            messages.Add(new ChatMessage(ChatRole.User, $"That answer could not be used: {problem} Answer again with JSON only, in the shape asked for."));
        }

        return new AiAnswer<T>(null, l["The AI's answer could not be used. Try again, or try a different model."], status);
    }

    /// <summary>Reads the JSON in an answer: the whole text, or the object inside a code fence or surrounding words.</summary>
    public static T? Read<T>(string? text, out string? problem)
        where T : class
    {
        problem = null;
        var json = text?.Trim() ?? string.Empty;
        var start = json.IndexOf('{', StringComparison.Ordinal);
        var end = json.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            problem = "it was not a JSON object.";
            return null;
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(json[start..(end + 1)], Json);
            if (value is null)
            {
                problem = "it was empty.";
            }

            return value;
        }
        catch (JsonException ex)
        {
            problem = "it was not valid JSON (" + ex.Message + ").";
            return null;
        }
    }

    /// <summary>
    /// AI-07: checks the workspace's provider with a question that carries nothing from the workspace. The error, or
    /// null when the provider answered. The call counts like any other.
    /// </summary>
    public async Task<string?> TestAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken)
    {
        var status = await settings.StatusAsync(workspaceId, cancellationToken);
        if (!status.Available || await settings.ConnectionAsync(workspaceId, cancellationToken) is not { } connection)
        {
            return Unavailable(status, await TimeZoneOfAsync(userId, cancellationToken));
        }

        using var client = clients.Create(connection, connection.Model);
        var watch = Stopwatch.StartNew();
        try
        {
            var response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "This is a connection test. Answer with the word OK and nothing else.")],
                new ChatOptions { MaxOutputTokens = 50 },
                cancellationToken);
            await RecordAsync(workspaceId, userId, AiFeature.ConnectionTest, connection, connection.Model, "connection-test", response.Usage, watch, succeeded: true, cancellationToken);
            return null;
        }
#pragma warning disable CA1031 // Whatever the provider throws, the admin gets a message and the call is counted.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            await RecordAsync(workspaceId, userId, AiFeature.ConnectionTest, connection, connection.Model, "connection-test", null, watch, succeeded: false, cancellationToken);
            LogCallFailed(ex, AiFeature.ConnectionTest, connection.Provider, workspaceId);
            return l["The AI service did not answer: {0}", ex.GetType().Name == nameof(AiClientFactory.AddressException) ? ex.Message : Describe(ex)];
        }
    }

    /// <summary>What went wrong, for the workspace admin who ran the test: the provider's own message, cut short.</summary>
    private static string Describe(Exception ex)
    {
        var message = (ex.InnerException ?? ex).Message;
        return message.Length > 300 ? message[..300] + "…" : message;
    }

    private async Task RecordAsync(Guid workspaceId, Guid? userId, AiFeature feature, AiConnection connection, string model, string prompt, UsageDetails? usage, Stopwatch watch, bool succeeded, CancellationToken cancellationToken)
    {
        db.AiUsage.Add(new AiUsage
        {
            WorkspaceId = workspaceId,
            UserId = userId,
            Feature = feature,
            Provider = connection.Provider,
            Model = model.Length > 200 ? model[..200] : model,
            Prompt = prompt,
            InputTokens = usage?.InputTokenCount ?? 0,
            OutputTokens = usage?.OutputTokenCount ?? 0,
            DurationMs = (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds),
            Succeeded = succeeded,
            CreatedUtc = time.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The AI call for {Feature} to {Provider} failed (workspace {WorkspaceId}).")]
    private partial void LogCallFailed(Exception exception, AiFeature feature, AiProvider provider, Guid workspaceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The AI's answer for {Feature} could not be used (attempt {Attempt}): {Problem}")]
    private partial void LogUnusableAnswer(AiFeature feature, int attempt, string? problem);
}
