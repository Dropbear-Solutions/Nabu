using System.Diagnostics;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Recording;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Nabu.Recorder.Windows.Desktop;

/// <summary>
/// DSK-01, DSK-03, DSK-04, DSK-07: windows, monitors and processes from Win32. The recorder is Per-Monitor V2 DPI aware,
/// so every coordinate here is in physical pixels on the virtual screen.
/// </summary>
internal static unsafe class NativeWindows
{
    /// <summary>The class of the frame ApplicationFrameHost draws around a packaged app's window.</summary>
    public const string FrameHostClass = "ApplicationFrameWindow";

    /// <summary>The class of a packaged app's own window, inside the frame.</summary>
    public const string CoreWindowClass = "Windows.UI.Core.CoreWindow";

    private static readonly Lazy<bool> SelfElevated = new(() => IsElevated(PInvoke.GetCurrentProcess()) == true);

    public static IReadOnlyList<MonitorInfo> Monitors()
    {
        var monitors = new List<MonitorInfo>();
        PInvoke.EnumDisplayMonitors(default, (RECT?)null, (monitor, _, _, _) =>
        {
            var info = new MONITORINFOEXW { monitorInfo = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFOEXW) } };
            if (PInvoke.GetMonitorInfo(monitor, (MONITORINFO*)&info))
            {
                var dpi = PInvoke.GetDpiForMonitor(monitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out var x, out _).Succeeded ? (int)x : Dpi.Default;
                var bounds = Rect(info.monitorInfo.rcMonitor);
                var primary = (info.monitorInfo.dwFlags & PInvoke.MONITORINFOF_PRIMARY) != 0;
                monitors.Add(new MonitorInfo(bounds, dpi, primary, info.szDevice.ToString()));
            }

            return true;
        }, default);
        return monitors;
    }

    /// <summary>The top-level window that contains <paramref name="window"/>.</summary>
    public static HWND Root(HWND window) => window.IsNull ? window : PInvoke.GetAncestor(window, GET_ANCESTOR_FLAGS.GA_ROOT);

    public static WindowSnapshot? Snapshot(HWND window)
    {
        if (window.IsNull)
        {
            return null;
        }

        var processId = ProcessOf(window);
        if (processId == 0)
        {
            return null;
        }

        var (path, elevated) = Process((int)processId);
        var frame = Frame(window);
        var dpi = PInvoke.GetDpiForWindow(window);
        return new WindowSnapshot(
            (nint)window.Value,
            (int)processId,
            ExcludedApps.ProcessName(path) ?? string.Empty,
            AppName(path),
            Title(window),
            frame,
            Dpi.Scale((int)dpi))
        {
            IsElevated = elevated,
        };
    }

    /// <summary>
    /// DSK-01, DSK-07 (ADR 0085): the process of the program a top-level window belongs to. A packaged app (Windows'
    /// Settings, Store apps) shows its window inside a frame of ApplicationFrameHost's; its own process is that of the
    /// <see cref="CoreWindowClass"/> window inside the frame, so steps name the app and excluded apps are matched by its
    /// name. A suspended app's frame may hold no such window: then it is ApplicationFrameHost's. 0 when the window is gone.
    /// </summary>
    public static uint ProcessOf(HWND window)
    {
        uint processId;
        if (PInvoke.GetWindowThreadProcessId(window, &processId) == 0)
        {
            return 0;
        }

        if (string.Equals(ClassName(window), FrameHostClass, StringComparison.Ordinal))
        {
            var app = PInvoke.FindWindowEx(window, HWND.Null, CoreWindowClass, null);
            uint appProcessId;
            if (!app.IsNull && PInvoke.GetWindowThreadProcessId(app, &appProcessId) != 0 && appProcessId != 0)
            {
                return appProcessId;
            }
        }

        return processId;
    }

    /// <summary>The program's name (its file name without <c>.exe</c>) of a top-level window; empty when it cannot be read.</summary>
    public static string ProcessName(HWND window) => ExcludedApps.ProcessName(Process((int)ProcessOf(window)).Path) ?? string.Empty;

    /// <summary>
    /// DSK-07 (ADR 0085): the visible, not minimised and not cloaked top-level windows that overlap <paramref name="area"/>,
    /// front to back (EnumWindows gives them in z-order), with their programs. Only names and frames are read, as for
    /// <see cref="Snapshot"/>: nothing inside the windows.
    /// </summary>
    public static IReadOnlyList<ScreenWindow> WindowsOver(PixelRect area)
    {
        var found = new List<(HWND Window, PixelRect Frame)>();
        PInvoke.EnumWindows((window, _) =>
        {
            if (PInvoke.IsWindowVisible(window) && !PInvoke.IsIconic(window) && !IsCloaked(window))
            {
                var frame = Frame(window);
                if (frame.IntersectsWith(area))
                {
                    found.Add((window, frame));
                }
            }

            return true;
        }, default);

        var names = new Dictionary<uint, string>();
        var windows = new List<ScreenWindow>(found.Count);
        foreach (var (window, frame) in found)
        {
            var processId = ProcessOf(window);
            if (!names.TryGetValue(processId, out var name))
            {
                name = ExcludedApps.ProcessName(Process((int)processId).Path) ?? string.Empty;
                names[processId] = name;
            }

            windows.Add(new ScreenWindow((nint)window.Value, name, frame) { Opaque = IsOpaque(window) });
        }

        return windows;
    }

    public static string? Title(HWND window)
    {
        var length = PInvoke.GetWindowTextLength(window);
        if (length <= 0)
        {
            return null;
        }

        Span<char> buffer = length < 512 ? stackalloc char[length + 1] : new char[length + 1];
        var read = PInvoke.GetWindowText(window, buffer);
        return read > 0 ? new string(buffer[..read]) : null;
    }

    /// <summary>The window's visible frame: DWMWA_EXTENDED_FRAME_BOUNDS, without the invisible resize borders and shadow.</summary>
    public static PixelRect Frame(HWND window)
    {
        RECT rect;
        if (PInvoke.DwmGetWindowAttribute(window, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &rect, (uint)sizeof(RECT)).Succeeded)
        {
            return Rect(rect);
        }

        return PInvoke.GetWindowRect(window, out rect) ? Rect(rect) : default;
    }

    /// <summary>The visible, not minimised top-level windows with a title, front to back.</summary>
    public static IReadOnlyList<(HWND Window, string Title, PixelRect Frame)> TitledWindows()
    {
        var windows = new List<(HWND, string, PixelRect)>();
        PInvoke.EnumWindows((window, _) =>
        {
            if (PInvoke.IsWindowVisible(window) && !PInvoke.IsIconic(window) && Title(window) is { } title)
            {
                windows.Add((window, title, Frame(window)));
            }

            return true;
        }, default);
        return windows;
    }

    public static PixelRect Rect(RECT rect) => PixelRect.FromEdges(rect.left, rect.top, rect.right, rect.bottom);

    private static string? ClassName(HWND window)
    {
        Span<char> buffer = stackalloc char[256];
        var length = PInvoke.GetClassName(window, buffer);
        return length > 0 ? new string(buffer[..length]) : null;
    }

    /// <summary>A window Windows keeps hidden though it says it is visible: on another virtual desktop, or a suspended app's.</summary>
    private static bool IsCloaked(HWND window)
    {
        uint cloaked;
        return PInvoke.DwmGetWindowAttribute(window, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(uint)).Succeeded && cloaked != 0;
    }

    /// <summary>
    /// Whether a window hides what is behind it in a capture. A layered window may be see-through, a click-through one
    /// usually is, and one left out of captures (as the recorder's own) shows what is behind it; when in doubt, it does not.
    /// </summary>
    private static bool IsOpaque(HWND window)
    {
        var style = (WINDOW_EX_STYLE)PInvoke.GetWindowLong(window, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        if ((style & (WINDOW_EX_STYLE.WS_EX_LAYERED | WINDOW_EX_STYLE.WS_EX_TRANSPARENT)) != 0)
        {
            return false;
        }

        return PInvoke.GetWindowDisplayAffinity(window, out var affinity) && affinity == (uint)WINDOW_DISPLAY_AFFINITY.WDA_NONE;
    }

    /// <summary>The program's path, and whether it runs as administrator while the recorder does not.</summary>
    private static (string? Path, bool Elevated) Process(int processId)
    {
        var process = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (process.IsNull)
        {
            // Windows refuses even the limited query for some protected processes; treat them as out of reach.
            return (null, !SelfElevated.Value);
        }

        try
        {
            Span<char> buffer = stackalloc char[1024];
            var size = (uint)buffer.Length;
            var path = PInvoke.QueryFullProcessImageName(process, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, buffer, ref size)
                ? new string(buffer[..(int)size])
                : null;
            var elevated = !SelfElevated.Value && IsElevated(process) != false;
            return (path, elevated);
        }
        finally
        {
            PInvoke.CloseHandle(process);
        }
    }

    /// <summary>Whether a process runs elevated; null when its token cannot be read (which an elevated process's often cannot).</summary>
    private static bool? IsElevated(HANDLE process)
    {
        if (!PInvoke.OpenProcessToken(process, TOKEN_ACCESS_MASK.TOKEN_QUERY, out var token))
        {
            return null;
        }

        try
        {
            TOKEN_ELEVATION elevation;
            return PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenElevation, &elevation, (uint)sizeof(TOKEN_ELEVATION), out _)
                ? elevation.TokenIsElevated != 0
                : null;
        }
        finally
        {
            PInvoke.CloseHandle(token);
        }
    }

    /// <summary>The program's display name, from its file description (Notepad, not notepad.exe).</summary>
    private static string? AppName(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            return string.IsNullOrEmpty(description) ? null : description;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
