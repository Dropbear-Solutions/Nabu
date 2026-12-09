using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nabu.Recorder.Core.Model;

/// <summary>The kinds of event the desktop recorder sends (event format 2, ADR 0045 and ADR 0068).</summary>
public static class EventTypes
{
    public const string Click = "click";
    public const string DoubleClick = "doubleClick";

    /// <summary>DSK-02: what was typed into a control, read when it lost focus.</summary>
    public const string Input = "input";

    /// <summary>The option chosen in a list or combo box.</summary>
    public const string Select = "select";

    /// <summary>A check box or radio button turned on or off.</summary>
    public const string Check = "check";

    /// <summary>DSK-05: a shortcut (a key with Ctrl, Alt or Windows, or Enter, Escape, Tab), never a character typed as text.</summary>
    public const string KeyPress = "keyPress";

    /// <summary>DSK-01: another window came to the front.</summary>
    public const string SwitchWindow = "switchWindow";

    /// <summary>A screenshot the person asked for with the hotkey.</summary>
    public const string Screenshot = "screenshot";

    /// <summary>DSK-07: an app the recorder must not capture came to the front: "Used <i>app</i>", with no screenshot.</summary>
    public const string ExcludedApp = "excludedApp";
}

/// <summary>
/// DSK-01 to DSK-07 (ADR 0068): one step as the desktop recorder sends it, event format 2 with the desktop fields.
/// Coordinates are physical pixels relative to the step's screenshot (DSK-04), whose size is <see cref="Viewport"/>.
/// </summary>
public sealed record DesktopEvent
{
    public const int FormatVersion = 2;

    public int Version { get; init; } = FormatVersion;

    /// <summary>The step's place in the recording (gaps allowed); with the step's id, what makes uploads idempotent.</summary>
    public int Order { get; init; }

    public required string Type { get; init; }

    public DateTimeOffset Timestamp { get; init; }

    /// <summary>The size of the screenshot, physical pixels; what the control and point are relative to.</summary>
    public SizeInfo? Viewport { get; init; }

    /// <summary>The scale of the monitor the step is on (1.5 at 150 %), as the extension sends the browser's.</summary>
    public double DevicePixelRatio { get; init; } = 1;

    public required AppInfo App { get; init; }

    public ControlInfo? Control { get; init; }

    public CaptureInfo? Capture { get; init; }

    /// <summary>Where the click was, relative to the screenshot.</summary>
    public PointInfo? Point { get; init; }

    /// <summary>Input: the text, read with UI Automation when the control lost focus. Never for a password (PRV-01).</summary>
    public string? Value { get; init; }

    /// <summary>The value was not read because the control holds a secret.</summary>
    public bool Masked { get; init; }

    public string? Option { get; init; }

    public bool? Checked { get; init; }

    public KeyChord? Keys { get; init; }

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static DesktopEvent FromJson(string json) =>
        JsonSerializer.Deserialize<DesktopEvent>(json, JsonOptions) ?? throw new JsonException("The event is empty.");
}

/// <summary>DSK-01: the program and its window. <see cref="ProcessName"/> is the file name without <c>.exe</c>.</summary>
public sealed record AppInfo
{
    public required string ProcessName { get; init; }

    /// <summary>The program's display name (its file description), such as <c>Notepad</c>.</summary>
    public string? Name { get; init; }

    public string? WindowTitle { get; init; }
}

/// <summary>DSK-02: the control, from UI Automation.</summary>
public sealed record ControlInfo
{
    public string? Name { get; init; }

    /// <summary>The UI Automation control type without its prefix: <c>Button</c>, <c>Edit</c>, <c>MenuItem</c>.</summary>
    public string? ControlType { get; init; }

    public string? AutomationId { get; init; }

    public string? ClassName { get; init; }

    /// <summary>UI Automation's IsPassword: nothing typed into it is ever read or kept (PRV-01).</summary>
    public bool IsPassword { get; init; }

    /// <summary>Relative to the screenshot, physical pixels.</summary>
    public RectInfo? BoundingBox { get; init; }
}

/// <summary>DSK-03, DSK-04: how the screenshot was taken: <c>monitor</c>, <c>window</c> or <c>region</c>, at which scale.</summary>
public sealed record CaptureInfo
{
    public required string Mode { get; init; }

    public double Scale { get; init; } = 1;
}

public sealed record SizeInfo(int Width, int Height);

public sealed record RectInfo(int X, int Y, int Width, int Height);

public sealed record PointInfo(int X, int Y);

/// <summary>DSK-05: a shortcut. <see cref="Key"/> is a letter or digit (upper case) or a named key such as <c>Enter</c> or <c>F5</c>.</summary>
public sealed record KeyChord
{
    public required string Key { get; init; }

    public bool Ctrl { get; init; }

    public bool Alt { get; init; }

    public bool Shift { get; init; }

    /// <summary>The Windows key.</summary>
    public bool Meta { get; init; }
}
