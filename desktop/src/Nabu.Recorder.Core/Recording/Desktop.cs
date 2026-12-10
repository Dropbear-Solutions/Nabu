using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Privacy;

namespace Nabu.Recorder.Core.Recording;

/// <summary>
/// DSK-01: a top-level window, in physical pixels (DSK-04). <see cref="Frame"/> is its visible frame
/// (DWMWA_EXTENDED_FRAME_BOUNDS); <see cref="AppName"/> the program's display name, from its file description.
/// </summary>
public sealed record WindowSnapshot(nint Handle, int ProcessId, string ProcessName, string? AppName, string? Title, PixelRect Frame, double Scale)
{
    /// <summary>
    /// The window belongs to a program running as administrator while the recorder is not: Windows does not let the
    /// recorder read its controls (UI Automation and the hooks see little of it), so its steps say only the app.
    /// </summary>
    public bool IsElevated { get; init; }
}

/// <summary>
/// DSK-02: a control from UI Automation: its Name, ControlType, AutomationId and ClassName, whether it is a password
/// control (IsPassword), and its bounding rectangle on the screen. <see cref="Handle"/> is the platform's element, kept
/// to read its value when it loses focus; the core never looks into it.
/// </summary>
public sealed record ElementSnapshot(string? Name, string? ControlType, string? AutomationId, string? ClassName, bool IsPassword, PixelRect Bounds)
{
    public object? Handle { get; init; }

    public int ProcessId { get; init; }

    /// <summary>Whether two snapshots are of the same control (the platform compares the elements themselves when it can).</summary>
    public bool SameControlAs(ElementSnapshot? other) =>
        other is not null
        && ((ReferenceEquals(Handle, other.Handle) && Handle is not null)
            || (ProcessId == other.ProcessId && ControlType == other.ControlType && AutomationId == other.AutomationId && Name == other.Name && Bounds == other.Bounds));
}

/// <summary>A captured frame of BGRA pixels and the part of the screen it shows.</summary>
public sealed record CapturedFrame(byte[] Pixels, int Width, int Height, int RowPitch, PixelRect ScreenBounds)
{
    /// <summary>
    /// The frame shows one window alone (Windows.Graphics.Capture of a window), not the screen: nothing that covers
    /// it or lies beside it is in it. False for a monitor, and for a window copied from the screen.
    /// </summary>
    public bool WindowOnly { get; init; }
}

/// <summary>
/// DSK-07: a visible top-level window, in physical pixels, and its program: no more than <see cref="IDesktop.WindowAt"/>
/// reads, so nothing of an excluded app is looked into. <see cref="Opaque"/> is false for a window what is behind it
/// may show through in a capture: a layered or click-through window, or one left out of captures (CAP-13).
/// </summary>
public sealed record ScreenWindow(nint Handle, string ProcessName, PixelRect Frame)
{
    public bool Opaque { get; init; } = true;
}

/// <summary>What UI Automation found on the screen for redaction, and whether it read everything.</summary>
public sealed record ScreenTextResult(IReadOnlyList<ScreenText> Texts, bool Complete)
{
    public static ScreenTextResult Empty { get; } = new([], Complete: true);
}

/// <summary>
/// DSK-01 to DSK-04: what the recorder asks of Windows. Nabu.Recorder.Windows implements it with Win32, UI Automation
/// on a multithreaded-apartment worker, and Windows.Graphics.Capture; tests implement it with fakes.
/// </summary>
public interface IDesktop
{
    IReadOnlyList<MonitorInfo> Monitors();

    WindowSnapshot? ForegroundWindow();

    /// <summary>The top-level window under a point on the screen.</summary>
    WindowSnapshot? WindowAt(PixelPoint point);

    Task<ElementSnapshot?> ElementAtAsync(PixelPoint point, CancellationToken cancellationToken);

    Task<ElementSnapshot?> FocusedElementAsync(CancellationToken cancellationToken);

    /// <summary>The control's text, with UI Automation's ValuePattern. Never called, and never answers, for a password control.</summary>
    Task<string?> ReadValueAsync(ElementSnapshot element, CancellationToken cancellationToken);

    /// <summary>Whether a check box or radio button is on, with TogglePattern or SelectionItemPattern.</summary>
    Task<bool?> ReadToggleAsync(ElementSnapshot element, CancellationToken cancellationToken);

    /// <summary>
    /// The windows and controls in <paramref name="area"/> that redaction looks at, read within a time limit. The windows
    /// of <paramref name="excluded"/> apps are not looked into (DSK-07).
    /// </summary>
    Task<ScreenTextResult> ScreenTextAsync(CaptureArea area, WindowSnapshot window, RedactionPolicy policy, ExcludedApps excluded, CancellationToken cancellationToken);

    /// <summary>DSK-07: the visible top-level windows that overlap <paramref name="area"/>, front to back.</summary>
    IReadOnlyList<ScreenWindow> WindowsOver(PixelRect area);

    /// <summary>A frame of <paramref name="area"/>: of the monitor, or of <paramref name="window"/> in window mode.</summary>
    Task<CapturedFrame?> CaptureAsync(CaptureArea area, WindowSnapshot window, CancellationToken cancellationToken);
}

/// <summary>DSK-01, DSK-05: what the hooks and hotkeys report, put on a queue by the hook callback and handled by a worker.</summary>
public abstract record InputSignal(DateTimeOffset At);

public enum MouseButton
{
    Left,
    Right,
    Middle,
}

/// <summary>A mouse button went down at <see cref="Point"/> (physical pixels on the virtual screen).</summary>
public sealed record MouseSignal(DateTimeOffset At, PixelPoint Point, MouseButton Button) : InputSignal(At);

/// <summary>
/// A shortcut was pressed. The hook sends only chords with Ctrl, Alt or Windows, and Enter, Escape and Tab (with or
/// without Shift); never a key that types a character.
/// </summary>
public sealed record ShortcutSignal(DateTimeOffset At, KeyChord Keys) : InputSignal(At);

/// <summary>Another window came to the front (EVENT_SYSTEM_FOREGROUND).</summary>
public sealed record ForegroundSignal(DateTimeOffset At) : InputSignal(At);

/// <summary>
/// DSK-02: the keyboard focus moved to another control (EVENT_OBJECT_FOCUS), by Tab, a shortcut, a dialog opening or a
/// click. It says nothing of where: the worker asks UI Automation when it gets to it.
/// </summary>
public sealed record FocusSignal(DateTimeOffset At) : InputSignal(At);

/// <summary>The person pressed the screenshot hotkey.</summary>
public sealed record ScreenshotSignal(DateTimeOffset At) : InputSignal(At);
