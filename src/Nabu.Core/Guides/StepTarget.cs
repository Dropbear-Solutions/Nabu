using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nabu.Core.Guides;

/// <summary>What a step's recorded target (<see cref="Step.TargetJson"/>) says about how it was recorded.</summary>
public static class StepTarget
{
    /// <summary>The words a page's element carries, as the recorder saw them: what PRV-06 masks in a web step's target.</summary>
    private static readonly string[] ElementWords = ["label", "text", "selector"];

    /// <summary>
    /// PRV-06: <paramref name="targetJson"/> with <paramref name="mask"/> applied to the words it keeps from the screen:
    /// a web element's label, text and selector, and a desktop control's name (DSK-02). The rest (tags, roles, boxes,
    /// the app) is left as it is. A target that is not a JSON object is dropped (null): it cannot be checked.
    /// </summary>
    public static string? Mask(string? targetJson, Func<string, string> mask)
    {
        ArgumentNullException.ThrowIfNull(mask);
        if (string.IsNullOrEmpty(targetJson))
        {
            return targetJson;
        }

        JsonObject target;
        try
        {
            if (JsonNode.Parse(targetJson) is not JsonObject parsed)
            {
                return null;
            }

            target = parsed;
        }
        catch (JsonException)
        {
            return null;
        }

        var changed = MaskStrings(target, ElementWords, mask);
        if (target["control"] is JsonObject control)
        {
            changed |= MaskStrings(control, ["name"], mask);
        }

        return changed ? target.ToJsonString() : targetJson;
    }

    private static bool MaskStrings(JsonObject node, string[] names, Func<string, string> mask)
    {
        var changed = false;
        foreach (var name in names)
        {
            if (node[name] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                var masked = mask(text);
                if (!string.Equals(masked, text, StringComparison.Ordinal))
                {
                    node[name] = masked;
                    changed = true;
                }
            }
        }

        return changed;
    }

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
