using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Windows.Automation;
using Nabu.Recorder.Windows.Capture;
using Windows.Win32;

namespace Nabu.Recorder.Windows.Desktop;

/// <summary>
/// DSK-01 to DSK-04 (ADR 0068): the recorder's view of Windows. Windows and monitors come from Win32, controls from UI
/// Automation on its own multithreaded-apartment thread, and frames from Windows.Graphics.Capture. A program running as
/// administrator while the recorder is not is out of reach of UI Automation (User Interface Privilege Isolation): its
/// windows are reported with <see cref="WindowSnapshot.IsElevated"/>, and its controls are not read.
/// </summary>
public sealed class WindowsDesktop : IDesktop, IDisposable
{
    private readonly UiAutomationWorker _automation = new();
    private readonly ScreenCapture _capture = new();

    public IReadOnlyList<MonitorInfo> Monitors() => NativeWindows.Monitors();

    public WindowSnapshot? ForegroundWindow() => NativeWindows.Snapshot(PInvoke.GetForegroundWindow());

    public WindowSnapshot? WindowAt(PixelPoint point) =>
        NativeWindows.Snapshot(NativeWindows.Root(PInvoke.WindowFromPhysicalPoint(new System.Drawing.Point(point.X, point.Y))));

    public async Task<ElementSnapshot?> ElementAtAsync(PixelPoint point, CancellationToken cancellationToken)
    {
        if (WindowAt(point) is { IsElevated: true })
        {
            return null;
        }

        return await _automation.ElementAtAsync(point, cancellationToken);
    }

    public async Task<ElementSnapshot?> FocusedElementAsync(CancellationToken cancellationToken)
    {
        if (ForegroundWindow() is { IsElevated: true })
        {
            return null;
        }

        return await _automation.FocusedElementAsync(cancellationToken);
    }

    public Task<string?> ReadValueAsync(ElementSnapshot element, CancellationToken cancellationToken) =>
        _automation.ReadValueAsync(element, cancellationToken);

    public Task<bool?> ReadToggleAsync(ElementSnapshot element, CancellationToken cancellationToken) =>
        _automation.ReadToggleAsync(element, cancellationToken);

    public Task<ScreenTextResult> ScreenTextAsync(CaptureArea area, WindowSnapshot window, RedactionPolicy policy, ExcludedApps excluded, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(excluded);

        // An elevated window's controls cannot be read, so in strict mode nothing in it can be shown to be safe.
        if (window.IsElevated && policy.NeedsScreenText)
        {
            return Task.FromResult(new ScreenTextResult([], Complete: false));
        }

        return _automation.ScreenTextAsync(area, window, policy, excluded, cancellationToken);
    }

    public IReadOnlyList<ScreenWindow> WindowsOver(PixelRect area) => NativeWindows.WindowsOver(area);

    public Task<CapturedFrame?> CaptureAsync(CaptureArea area, WindowSnapshot window, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(area);
        ArgumentNullException.ThrowIfNull(window);
        if (area.Mode == CaptureMode.Window)
        {
            return _capture.CaptureWindowAsync(window.Handle, window.Frame, cancellationToken);
        }

        var monitor = CaptureGeometry.MonitorFor(Monitors(), area.Bounds);
        return monitor is null ? Task.FromResult<CapturedFrame?>(null) : _capture.CaptureMonitorAsync(monitor.Bounds, cancellationToken);
    }

    /// <summary>For the UI tests: the control with <paramref name="automationId"/> in <paramref name="window"/>.</summary>
    internal Task<ElementSnapshot?> FindAsync(nint window, string automationId, CancellationToken cancellationToken) =>
        _automation.FindAsync(window, automationId, cancellationToken);

    /// <summary>The double-click time the person set in Windows.</summary>
    public static TimeSpan DoubleClickTime() => TimeSpan.FromMilliseconds(PInvoke.GetDoubleClickTime());

    /// <summary>How far apart, in physical pixels, two clicks may be and still be a double-click.</summary>
    public static int DoubleClickDistance() =>
        Math.Max(PInvoke.GetSystemMetrics(global::Windows.Win32.UI.WindowsAndMessaging.SYSTEM_METRICS_INDEX.SM_CXDOUBLECLK), 4);

    public void Dispose()
    {
        _automation.Dispose();
        _capture.Dispose();
    }
}
