using System.Text.Json;

namespace Nabu.Core.Guides;

/// <summary>What a step's recorded target (<see cref="Step.TargetJson"/>) says about how it was recorded.</summary>
public static class StepTarget
{
    /// <summary>
    /// CAP-14 (ADR 0076): the step is a click into a frame the extension could not get into, so what was done inside
    /// the frame is not known. Recorded in the target as <c>"frameNotReached": true</c>.
    /// </summary>
    public static bool FrameNotReached(string? targetJson)
    {
        if (targetJson is null || !targetJson.Contains("frameNotReached", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(targetJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("frameNotReached", out var value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
