using Nabu.Core.Privacy;
using Nabu.Recorder.Core.Geometry;

namespace Nabu.Recorder.Core.Privacy;

/// <summary>
/// PRV-04, PRV-05 (ADR 0047, ADR 0068): what the recorder hides on the person's computer, before anything is kept:
/// the workspace's window and control name rules (always), and in strict mode whatever the server's detectors find,
/// in pixels and in text. The workspace, the organisation (DSK-11) and the person can each turn strict mode on; none can
/// turn it off for the others.
/// </summary>
public sealed record RedactionPolicy
{
    /// <summary>The mask the server and the extension use for text that was hidden.</summary>
    public const string Mask = SensitiveText.Mask;

    public static RedactionPolicy None { get; } = new();

    public bool StrictMode { get; init; }

    /// <summary>What strict mode looks for: the server's detectors, with the workspace's settings and patterns.</summary>
    public DetectionOptions Detectors { get; init; } = DetectionOptions.Default;

    /// <summary>Windows whose title contains one of these (ignoring case) are blurred whole and left out of steps.</summary>
    public IReadOnlyList<string> WindowNames { get; init; } = [];

    /// <summary>Controls whose UI Automation name or automation id is one of these (ignoring case) are blurred and left out of steps.</summary>
    public IReadOnlyList<string> ControlNames { get; init; } = [];

    /// <summary>Whether anything must be looked for in the screen before a screenshot is kept.</summary>
    public bool NeedsScreenText => StrictMode || ControlNames.Count > 0 || WindowNames.Count > 0;

    public bool IsWindowHidden(string? title) =>
        !string.IsNullOrWhiteSpace(title) && WindowNames.Any(n => !string.IsNullOrWhiteSpace(n) && title.Contains(n.Trim(), StringComparison.OrdinalIgnoreCase));

    public bool IsControlHidden(string? name, string? automationId) =>
        ControlNames.Any(n => Same(n, name) || Same(n, automationId));

    /// <summary>Text as a step may keep it: in strict mode, with what the detectors find masked.</summary>
    public string? MaskText(string? text) => StrictMode && !string.IsNullOrEmpty(text) ? SensitiveText.MaskText(text, Detectors) : text;

    /// <summary>Whether the detectors find anything in <paramref name="text"/>.</summary>
    public bool HasSensitiveText(string? text) => !string.IsNullOrWhiteSpace(text) && SensitiveText.Find(text, Detectors).Count > 0;

    private static bool Same(string? rule, string? value) =>
        !string.IsNullOrWhiteSpace(rule) && !string.IsNullOrWhiteSpace(value) && string.Equals(rule.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>What a piece of text on the screen is.</summary>
public enum ScreenTextKind
{
    /// <summary>A control inside a window, from UI Automation.</summary>
    Control,

    /// <summary>A top-level window: <see cref="ScreenText.Name"/> is its title.</summary>
    Window,
}

/// <summary>
/// A piece of text on the screen, from UI Automation (DSK-02), with its bounds on the screen in physical pixels.
/// <see cref="Value"/> is never read from a password control (PRV-01): such a control is blurred whole.
/// </summary>
public sealed record ScreenText(PixelRect Bounds, ScreenTextKind Kind, string? Name, string? Value = null, string? AutomationId = null, bool IsPassword = false);

/// <summary>
/// PRV-04, PRV-05 (ADR 0047, ADR 0068): which parts of a screenshot to blur before it is kept. The same rules as the
/// extension's: each box gets 3 pixels of margin (at 100 %); in strict mode, a screen that could not be read through is
/// blurred whole.
/// </summary>
public static class RedactionPlanner
{
    /// <summary>The margin around each blurred box, in logical pixels.</summary>
    public const int Margin = 3;

    /// <param name="area">What the screenshot shows.</param>
    /// <param name="texts">The windows and controls in it, as far as they were read.</param>
    /// <param name="complete">False when reading them stopped early (too many, or too slow).</param>
    /// <returns>Rectangles relative to the screenshot, cut to it.</returns>
    public static IReadOnlyList<PixelRect> BlurRegions(CaptureArea area, IReadOnlyList<ScreenText> texts, RedactionPolicy policy, bool complete = true)
    {
        ArgumentNullException.ThrowIfNull(area);
        ArgumentNullException.ThrowIfNull(texts);
        ArgumentNullException.ThrowIfNull(policy);
        var whole = new PixelRect(0, 0, area.ImageSize.Width, area.ImageSize.Height);
        if (policy.StrictMode && !complete)
        {
            return [whole];
        }

        var margin = Dpi.ToPhysical(Margin, area.Scale);
        var regions = new List<PixelRect>();
        foreach (var text in texts)
        {
            if (Hides(text, policy) && area.ToImage(text.Bounds.Inflate(margin)) is { } region)
            {
                regions.Add(region);
            }
        }

        return regions.Exists(r => r.Contains(whole)) ? [whole] : regions;
    }

    private static bool Hides(ScreenText text, RedactionPolicy policy) => text.Kind switch
    {
        // A window's title in strict mode is checked as the text of its title bar, a control.
        ScreenTextKind.Window => policy.IsWindowHidden(text.Name),
        _ => policy.IsControlHidden(text.Name, text.AutomationId)
            || (policy.StrictMode && (text.IsPassword || policy.HasSensitiveText(text.Name) || policy.HasSensitiveText(text.Value))),
    };
}
