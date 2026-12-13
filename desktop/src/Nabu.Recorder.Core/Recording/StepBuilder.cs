using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Privacy;

namespace Nabu.Recorder.Core.Recording;

/// <summary>
/// DSK-01 to DSK-07 (ADR 0068): turns what the recorder saw into the events it sends. Everything a step says is checked
/// here, before it is kept: PRV-01 (nothing typed into a password control, not even a shortcut pressed in one), DSK-07
/// (an excluded app keeps only its names), PRV-05 (a window or control named by a rule keeps no title, name or value)
/// and, in strict mode, what the detectors find is masked (PRV-04). Coordinates become physical pixels relative to the
/// screenshot (DSK-04).
/// </summary>
public sealed class StepBuilder(RedactionPolicy policy, ExcludedApps excluded)
{
    /// <summary>The longest value kept, as the server's cap.</summary>
    public const int MaxValueLength = 2000;

    public RedactionPolicy Policy => policy;

    public bool IsExcluded(WindowSnapshot window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return excluded.IsExcluded(window.ProcessName);
    }

    public DesktopEvent Click(int order, DateTimeOffset at, WindowSnapshot window, ElementSnapshot? element, PixelPoint point, CaptureArea? area, bool doubleClick = false) =>
        Base(order, at, doubleClick ? EventTypes.DoubleClick : EventTypes.Click, window, area) with
        {
            Control = Control(window, element, area),
            Point = area?.ToImage(point) is { } p ? new PointInfo(p.X, p.Y) : null,
        };

    /// <summary>What was typed into a control, read when it lost focus. A password control's value is never kept.</summary>
    public DesktopEvent Input(int order, DateTimeOffset at, WindowSnapshot window, ElementSnapshot element, string? value, CaptureArea? area)
    {
        ArgumentNullException.ThrowIfNull(element);
        var hidden = Hidden(window, element);
        return Base(order, at, EventTypes.Input, window, area) with
        {
            Control = Control(window, element, area),
            Value = hidden ? null : Cap(policy.MaskText(value)),
            Masked = hidden,
        };
    }

    /// <summary>
    /// PRV-01: focus left a password control. Its value is never read, so there is none to pass: the step says only that
    /// a password was entered there (masked, with the control's name), as the extension's step for a password field does.
    /// </summary>
    public DesktopEvent SecretInput(int order, DateTimeOffset at, WindowSnapshot window, ElementSnapshot element, CaptureArea? area) =>
        Input(order, at, window, element, null, area) with { Value = null, Masked = true };

    public DesktopEvent Select(int order, DateTimeOffset at, WindowSnapshot window, ElementSnapshot element, string? option, CaptureArea? area)
    {
        ArgumentNullException.ThrowIfNull(element);
        var hidden = Hidden(window, element);
        return Base(order, at, EventTypes.Select, window, area) with
        {
            Control = Control(window, element, area),
            Option = hidden ? null : Cap(policy.MaskText(option)),
            Masked = hidden,
        };
    }

    public DesktopEvent Check(int order, DateTimeOffset at, WindowSnapshot window, ElementSnapshot element, bool isChecked, CaptureArea? area) =>
        Base(order, at, EventTypes.Check, window, area) with { Control = Control(window, element, area), Checked = isChecked };

    /// <summary>A shortcut; in a password control only that a key was pressed, never which (PRV-01).</summary>
    public DesktopEvent KeyPress(int order, DateTimeOffset at, WindowSnapshot window, ElementSnapshot? element, KeyChord keys, CaptureArea? area)
    {
        var secret = element?.IsPassword == true;
        return Base(order, at, EventTypes.KeyPress, window, area) with
        {
            Control = Control(window, element, area),
            Keys = secret ? null : keys,
            Masked = secret,
        };
    }

    public DesktopEvent SwitchWindow(int order, DateTimeOffset at, WindowSnapshot window, CaptureArea? area) =>
        Base(order, at, EventTypes.SwitchWindow, window, area);

    public DesktopEvent Screenshot(int order, DateTimeOffset at, WindowSnapshot window, CaptureArea? area) =>
        Base(order, at, EventTypes.Screenshot, window, area);

    /// <summary>DSK-07: "Used <i>app</i>": the app's names and nothing else, never a screenshot.</summary>
    public static DesktopEvent ExcludedApp(int order, DateTimeOffset at, WindowSnapshot window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var process = ExcludedApps.ProcessName(window.ProcessName) ?? "app";
        return new DesktopEvent
        {
            Order = order,
            Timestamp = at,
            Type = EventTypes.ExcludedApp,
            App = new AppInfo { ProcessName = process, Name = string.IsNullOrWhiteSpace(window.AppName) ? process : window.AppName.Trim() },
        };
    }

    private DesktopEvent Base(int order, DateTimeOffset at, string type, WindowSnapshot window, CaptureArea? area)
    {
        ArgumentNullException.ThrowIfNull(window);
        var process = ExcludedApps.ProcessName(window.ProcessName) ?? "app";
        return new DesktopEvent
        {
            Order = order,
            Timestamp = at,
            Type = type,
            Viewport = area is null ? null : new SizeInfo(area.ImageSize.Width, area.ImageSize.Height),
            DevicePixelRatio = area?.Scale ?? window.Scale,
            App = new AppInfo
            {
                ProcessName = process,
                Name = string.IsNullOrWhiteSpace(window.AppName) ? process : window.AppName.Trim(),
                WindowTitle = policy.IsWindowHidden(window.Title) ? null : policy.MaskText(window.Title?.Trim()),
            },
            Capture = area is null ? null : new CaptureInfo { Mode = ModeName(area.Mode), Scale = area.Scale },
        };
    }

    private ControlInfo? Control(WindowSnapshot window, ElementSnapshot? element, CaptureArea? area)
    {
        if (element is null)
        {
            return null;
        }

        var box = area?.ToImage(element.Bounds) is { } b ? new RectInfo(b.X, b.Y, b.Width, b.Height) : null;
        if (Hidden(window, element) && !element.IsPassword)
        {
            // PRV-05: the rule's control (or a control of the rule's window) is named by its type only.
            return new ControlInfo { ControlType = element.ControlType, BoundingBox = box };
        }

        return new ControlInfo
        {
            Name = policy.MaskText(element.Name?.Trim()),
            ControlType = element.ControlType,
            AutomationId = policy.MaskText(element.AutomationId?.Trim()),
            ClassName = element.ClassName,
            IsPassword = element.IsPassword,
            BoundingBox = box,
        };
    }

    private bool Hidden(WindowSnapshot window, ElementSnapshot element) =>
        element.IsPassword || policy.IsWindowHidden(window.Title) || policy.IsControlHidden(element.Name, element.AutomationId);

    /// <summary>The capture mode as the server reads it.</summary>
    public static string ModeName(CaptureMode mode) => mode switch
    {
        CaptureMode.Window => "window",
        CaptureMode.Region => "region",
        _ => "monitor",
    };

    private static string? Cap(string? text) => text is { Length: > MaxValueLength } ? text[..MaxValueLength] : text;
}

/// <summary>
/// DSK-05 (ADR 0068): which key presses become steps, as for the extension (CAP-26): a key with Ctrl, Alt or Windows,
/// and Enter, Escape and Tab outside text controls. Editing shortcuts in a text control (copy, paste, undo, select all,
/// moving by word), AltGr (Ctrl+Alt, which types characters on many layouts) and the recorder's own hotkeys are left out.
/// </summary>
public static class ShortcutFilter
{
    private static readonly HashSet<string> EditingKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "A", "C", "V", "X", "Z", "Y", "Left", "Right", "Up", "Down", "Home", "End", "Backspace", "Delete", "Insert",
    };

    public static bool Keep(KeyChord keys, ElementSnapshot? focused, IEnumerable<Settings.Hotkey>? hotkeys = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Ctrl && keys.Alt)
        {
            return false;
        }

        if (hotkeys?.Any(h => h.Ctrl == keys.Ctrl && h.Alt == keys.Alt && h.Shift == keys.Shift && h.Win == keys.Meta && string.Equals(h.Key, keys.Key, StringComparison.OrdinalIgnoreCase)) == true)
        {
            return false;
        }

        var inText = ControlTypes.TakesText(focused?.ControlType) || focused?.IsPassword == true;
        if (keys.Ctrl || keys.Alt || keys.Meta)
        {
            return !(inText && keys.Ctrl && !keys.Alt && !keys.Meta && EditingKeys.Contains(keys.Key));
        }

        return !inText && keys.Key is "Enter" or "Escape" or "Tab";
    }

    /// <summary>
    /// DSK-02: Tab, Shift+Tab and Enter move on from a text control (to the next control, or past what was entered). They
    /// type no character into a field a step could keep, so the recorder may react to them; it still never sees text.
    /// </summary>
    public static bool MovesFocus(KeyChord keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return !keys.Ctrl && !keys.Alt && !keys.Meta && keys.Key is "Tab" or "Enter";
    }
}
