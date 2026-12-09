using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Nabu.Recorder.Windows.Desktop;

/// <summary>DSK-04, CAP-13 (ADR 0068): how the recorder's own windows behave on the screen.</summary>
public static class DisplaySettings
{
    /// <summary>
    /// DSK-04: Per-Monitor V2 DPI awareness, so Windows reports physical pixels everywhere. The app sets it in its
    /// manifest; this is for processes without one (the UI tests). It fails harmlessly when already set.
    /// </summary>
    public static bool UsePerMonitorV2() =>
        PInvoke.SetProcessDpiAwarenessContext(new DPI_AWARENESS_CONTEXT(-4));

    /// <summary>
    /// CAP-13: keeps a window of the recorder (the indicator, the step preview, the settings) out of every capture:
    /// Windows.Graphics.Capture, GDI and other programs' screen captures all see what is behind it.
    /// </summary>
    public static bool ExcludeFromCapture(nint window) =>
        PInvoke.SetWindowDisplayAffinity((HWND)window, WINDOW_DISPLAY_AFFINITY.WDA_EXCLUDEFROMCAPTURE);
}
