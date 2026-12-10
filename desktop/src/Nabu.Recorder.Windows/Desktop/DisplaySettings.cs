using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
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

    /// <summary>
    /// CAP-13 (ADR 0085): keeps every top-level window of this process out of captures from when Windows creates or
    /// shows it, including those no code of the recorder makes itself: the tray icon's menu, drop-down lists and
    /// tooltips, which WPF and DevExpress open as windows of their own. Call it on the interface thread: the hook is out
    /// of context, so Windows calls back on that thread's message loop. Dispose to stop.
    /// </summary>
    public static IDisposable ExcludeOwnWindowsFromCapture() => new OwnWindows();

    private sealed class OwnWindows : IDisposable
    {
        /// <summary>OBJID_WINDOW: the event is about the window itself, not something inside it.</summary>
        private const int WindowObject = 0;

        // Kept in a field so the delegate lives as long as the hook.
        private readonly WINEVENTPROC _proc;
        private HWINEVENTHOOK _hook;

        public OwnWindows()
        {
            _proc = Created;
            _hook = PInvoke.SetWinEventHook(
                PInvoke.EVENT_OBJECT_CREATE, PInvoke.EVENT_OBJECT_SHOW, default, _proc, (uint)Environment.ProcessId, 0,
                PInvoke.WINEVENT_OUTOFCONTEXT);
        }

        public void Dispose()
        {
            if (!_hook.IsNull)
            {
                PInvoke.UnhookWinEvent(_hook);
                _hook = default;
            }
        }

        private void Created(HWINEVENTHOOK hook, uint @event, HWND window, int idObject, int idChild, uint eventThread, uint eventTime)
        {
            if (@event is PInvoke.EVENT_OBJECT_CREATE or PInvoke.EVENT_OBJECT_SHOW && idObject == WindowObject && idChild == 0
                && !window.IsNull && NativeWindows.Root(window) == window)
            {
                ExcludeFromCapture(window);
            }
        }
    }
}
