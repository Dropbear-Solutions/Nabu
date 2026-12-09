using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Guides;

/// <summary>A screenshot a step showed, as <see cref="StepImageTokens"/> keeps it for an undo.</summary>
public sealed record SealedStepImage(string Key, int Width, int Height, string? ViewJson, DateTime? FlattenedUtc, DateTime? FlattenDueUtc);

/// <summary>
/// EDT-06 and EDT-10 (ADR 0056, amended 2026-12-09): what lets the editor undo replacing or removing a step's
/// screenshot. When a screenshot is replaced or removed, the server seals what the step showed (the stored image's
/// key, its size, its layers and where it stood in the redaction review) into a token that only the server can read,
/// bound to the guide and the step and valid for <see cref="StepService.UndoWindow"/>. Bringing the screenshot back
/// takes that token and never a key: a client cannot name a stored file, see one, or move one to another step. The
/// image's original (PRV-07) is not sealed, so an undo never gives one back.
/// </summary>
public sealed class StepImageTokens(IDataProtectionProvider protection, TimeProvider time)
{
    private const string Purpose = "Nabu.StepImageUndo.v1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private ITimeLimitedDataProtector Protector => protection.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    /// <summary>The token for the screenshot <paramref name="step"/> shows now; null when it shows none.</summary>
    public string? Seal(Step step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step is not { ImageBlobKey: { } key, ImageWidth: { } width, ImageHeight: { } height })
        {
            return null;
        }

        var now = time.GetUtcNow();
        var payload = new Payload(step.GuideId, step.Id, now.UtcDateTime, key, width, height, step.ViewJson, step.ImageFlattenedUtc, step.FlattenDueUtc);
        return Protector.Protect(JsonSerializer.Serialize(payload, Json), now + StepService.UndoWindow);
    }

    /// <summary>
    /// The screenshot a token keeps, when the server made it for this step of this guide less than
    /// <see cref="StepService.UndoWindow"/> ago; null otherwise.
    /// </summary>
    public SealedStepImage? Open(string? token, Guid guideId, Guid stepId)
    {
        if (string.IsNullOrEmpty(token) || token.Length > Step.ViewJsonMaxLength * 4)
        {
            return null;
        }

        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(Protector.Unprotect(token, out _), Json);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }

        return payload is not null
            && payload.GuideId == guideId
            && payload.StepId == stepId
            && time.GetUtcNow().UtcDateTime - payload.SealedUtc < StepService.UndoWindow
            && !string.IsNullOrEmpty(payload.Key)
            ? new SealedStepImage(payload.Key, payload.Width, payload.Height, payload.ViewJson, payload.FlattenedUtc, payload.FlattenDueUtc)
            : null;
    }

    private sealed record Payload(
        Guid GuideId,
        Guid StepId,
        DateTime SealedUtc,
        string Key,
        int Width,
        int Height,
        string? ViewJson,
        DateTime? FlattenedUtc,
        DateTime? FlattenDueUtc);
}
