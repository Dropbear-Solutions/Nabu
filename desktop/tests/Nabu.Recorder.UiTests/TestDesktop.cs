using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Windows.Desktop;

namespace Nabu.Recorder.UiTests;

/// <summary>Starts the test app and drives it with synthetic input, as a person would with the mouse and keyboard.</summary>
internal static partial class TestDesktop
{
    /// <summary>
    /// The display scale a run is for, in per cent (100, 150 or 200), on a machine where someone set it
    /// (docs/desktop-recorder.md, "Every scale"). With it set, a monitor at another scale fails the scale's test instead of
    /// skipping it, so a run meant for 150 % cannot quietly test nothing.
    /// </summary>
    public const string ScaleVariable = "NABU_UI_SCALE";

    /// <summary>The program of Windows' Settings app, inside ApplicationFrameHost's frame.</summary>
    public const string SettingsProcess = "SystemSettings";

    public const byte Escape = 0x1B;
    public const byte Enter = 0x0D;

    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint KeyUp = 0x0002;
    private const byte ControlKey = 0x11;
    private const byte AltKey = 0x12;

    public static string TestAppPath { get; } =
        typeof(TestDesktop).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "TestApp").Value!;

    /// <summary>Skips the test unless it runs on a Windows desktop.</summary>
    public static void RequireWindows() =>
        Assert.SkipUnless(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && Environment.UserInteractive, "The UI tests need an interactive Windows desktop.");

    /// <summary>
    /// DSK-04: a case for one display scale runs only on a monitor at that scale. Otherwise it is skipped with the scale the
    /// monitor is at and how to test the other, or fails when <see cref="ScaleVariable"/> says the run is for that scale.
    /// </summary>
    public static void RequireScale(double actual, double wanted)
    {
        if (Math.Abs(actual - wanted) < 0.01)
        {
            return;
        }

        var have = Percent(actual);
        var want = Percent(wanted);
        if (int.TryParse(Environment.GetEnvironmentVariable(ScaleVariable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var meant)
            && meant == (int)Math.Round(wanted * 100))
        {
            Assert.Fail($"{ScaleVariable} is {meant}, but the test app's monitor is at {have}: set Windows' display scale to {want} before running the tests.");
        }

        Assert.Skip($"Not tested at {want}: the test app's monitor is at {have}. Set the display scale to {want} and run again (docs/desktop-recorder.md, \"Every scale\").");
    }

    public static async Task<TestApp> StartAppAsync(params string[] arguments)
    {
        var process = Process.Start(new ProcessStartInfo(TestAppPath, arguments) { UseShellExecute = false })!;
        var clock = Stopwatch.StartNew();
        while (process.MainWindowHandle == 0 && clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            process.Refresh();
        }

        process.MainWindowHandle.Should().NotBe(0, "the test app shows its window");
        SetForegroundWindow(process.MainWindowHandle);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        return new TestApp(process);
    }

    /// <summary>
    /// Starts Notepad and returns its window. Windows 11 starts the Notepad app from the Store in a process of its own, so
    /// the window is found by its program rather than by the process started. Skips where Windows has no Notepad.
    /// </summary>
    public static async Task<OtherApp> StartNotepadAsync()
    {
        var path = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        Assert.SkipUnless(File.Exists(path), "This test needs Notepad, which this Windows does not have.");
        var before = Notepads().ToList();
        using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }))
        {
        }

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (Notepads().FirstOrDefault(w => !before.Exists(b => b.Handle == w.Handle)) is { } window)
            {
                await BringToFrontAsync(window.Handle);

                // Windows 11's Notepad keeps every window in one process: one the person had open is never ended.
                return new OtherApp(window.Handle, window.ProcessId, ownsProcess: !before.Exists(b => b.ProcessId == window.ProcessId));
            }

            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        throw new InvalidOperationException("Notepad did not show a new window within 30 seconds (Windows 11 may have opened a tab in a Notepad window already open: close it and run again).");
    }

    /// <summary>
    /// DSK-01 (ADR 0085): opens Windows' Settings app, a packaged app whose window is a frame of ApplicationFrameHost's
    /// around the window of SystemSettings. Null where this Windows has no Settings app (a server without it, a locked
    /// down image) or it does not open within 30 seconds; the test then goes on without it. A Settings window the person
    /// had open is used and left open.
    /// </summary>
    public static async Task<OtherApp?> StartSettingsAsync()
    {
        var before = SettingsWindows().ToList();
        try
        {
            using (Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true }))
            {
            }
        }
        catch (Win32Exception)
        {
            return null;
        }

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (SettingsWindows().FirstOrDefault() is { } window)
            {
                await BringToFrontAsync(window.Handle);
                return new OtherApp(window.Handle, window.ProcessId, ownsProcess: false) { LeaveOpen = before.Count > 0 };
            }

            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        return null;
    }

    /// <summary>
    /// Brings <paramref name="window"/> to the front, as a person switching to it would, and fails when Windows refuses.
    /// Windows lets a program do so only just after input; a press of Alt counts, and on its own it is not a shortcut the
    /// recorder keeps.
    /// </summary>
    public static async Task BringToFrontAsync(nint window)
    {
        if (!SetForegroundWindow(window) || GetForegroundWindow() != window)
        {
            keybd_event(AltKey, 0, 0, 0);
            keybd_event(AltKey, 0, KeyUp, 0);
            SetForegroundWindow(window);
        }

        await Task.Delay(500, TestContext.Current.CancellationToken);
        GetForegroundWindow().Should().Be(window, "the window was brought to the front");
    }

    /// <summary>The window at the front now.</summary>
    public static nint Foreground() => GetForegroundWindow();

    public static async Task ClickAsync(PixelPoint point)
    {
        SetCursorPos(point.X, point.Y).Should().BeTrue();
        mouse_event(LeftDown, 0, 0, 0, 0);
        mouse_event(LeftUp, 0, 0, 0, 0);
        await Task.Delay(400, TestContext.Current.CancellationToken);
    }

    /// <summary>Presses the left button at <paramref name="from"/>, moves to <paramref name="to"/> in steps, and lets go there.</summary>
    public static async Task DragAsync(PixelPoint from, PixelPoint to)
    {
        SetCursorPos(from.X, from.Y).Should().BeTrue();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        mouse_event(LeftDown, 0, 0, 0, 0);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        for (var i = 1; i <= 10; i++)
        {
            SetCursorPos(from.X + ((to.X - from.X) * i / 10), from.Y + ((to.Y - from.Y) * i / 10));
            await Task.Delay(30, TestContext.Current.CancellationToken);
        }

        mouse_event(LeftUp, 0, 0, 0, 0);
        await Task.Delay(300, TestContext.Current.CancellationToken);
    }

    /// <summary>Types upper-case letters and digits as their keys, without Shift, so they arrive in lower case.</summary>
    public static async Task TypeAsync(string keys)
    {
        foreach (var key in keys)
        {
            keybd_event((byte)key, 0, 0, 0);
            keybd_event((byte)key, 0, KeyUp, 0);
        }

        await Task.Delay(200, TestContext.Current.CancellationToken);
    }

    public static async Task KeyAsync(byte key)
    {
        keybd_event(key, 0, 0, 0);
        keybd_event(key, 0, KeyUp, 0);
        await Task.Delay(300, TestContext.Current.CancellationToken);
    }

    public static async Task ControlAsync(char key)
    {
        keybd_event(ControlKey, 0, 0, 0);
        keybd_event((byte)key, 0, 0, 0);
        keybd_event((byte)key, 0, KeyUp, 0);
        keybd_event(ControlKey, 0, KeyUp, 0);
        await Task.Delay(200, TestContext.Current.CancellationToken);
    }

    public static void Move(nint window, PixelPoint to) =>
        SetWindowPos(window, 0, to.X, to.Y, 0, 0, 0x0001 /* SWP_NOSIZE */ | 0x0004 /* SWP_NOZORDER */).Should().BeTrue();

    /// <summary>Puts <paramref name="window"/> at <paramref name="bounds"/> (physical pixels), first restoring it when it is maximised.</summary>
    public static void Place(nint window, PixelRect bounds)
    {
        ShowWindow(window, 9 /* SW_RESTORE */);
        SetWindowPos(window, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0004 /* SWP_NOZORDER */).Should().BeTrue();
    }

    /// <summary>
    /// Runs <paramref name="action"/> on a WPF thread of its own (a single-threaded apartment with a running dispatcher),
    /// as the app runs the region picker, and shuts the thread down when it has finished.
    /// </summary>
    public static async Task<T> OnUiThreadAsync<T>(Func<Task<T>> action)
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "UI test dispatcher",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task;
        try
        {
            return await dispatcher.InvokeAsync(action).Task.Unwrap();
        }
        finally
        {
            dispatcher.InvokeShutdown();
            thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    private static string Percent(double scale) => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(scale * 100):0} %");

    private static IEnumerable<WindowSnapshot> Notepads() => WindowsOf("notepad");

    private static IEnumerable<WindowSnapshot> SettingsWindows() => WindowsOf(SettingsProcess);

    private static IEnumerable<WindowSnapshot> WindowsOf(string program) =>
        NativeWindows.TitledWindows()
            .Select(w => NativeWindows.Snapshot(w.Window))
            .OfType<WindowSnapshot>()
            .Where(w => string.Equals(w.ProcessName, program, StringComparison.OrdinalIgnoreCase));

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [LibraryImport("user32.dll")]
    private static partial void mouse_event(uint flags, int dx, int dy, int data, nint extraInfo);

    [LibraryImport("user32.dll")]
    private static partial void keybd_event(byte key, byte scan, uint flags, nint extraInfo);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);
}

/// <summary>The running test app; closed when disposed.</summary>
internal sealed class TestApp(Process process) : IDisposable
{
    public nint Window => process.MainWindowHandle;

    public void Dispose()
    {
        if (!process.HasExited)
        {
            process.Kill();
            process.WaitForExit(5000);
        }

        process.Dispose();
    }
}

/// <summary>
/// A program of Windows the tests use (Notepad, Settings), found by its window. Disposing ends its process when the test
/// started it, and otherwise only asks its window to close, unless it is to be left open.
/// </summary>
internal sealed partial class OtherApp(nint window, int processId, bool ownsProcess) : IDisposable
{
    private const uint Close = 0x0010;

    public nint Window => window;

    /// <summary>The window was open before the test: it is left as it was.</summary>
    public bool LeaveOpen { get; init; }

    public void Dispose()
    {
        if (LeaveOpen)
        {
            return;
        }

        if (!ownsProcess)
        {
            PostMessageW(window, Close, 0, 0);
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill();
            process.WaitForExit(5000);
        }
        catch (ArgumentException)
        {
            // It has already ended.
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
}

/// <summary>
/// DSK-07: the real desktop, with a note of every call that looks at the screen or into a program (a capture, UI
/// Automation, a value), so a test can show that an excluded app was never looked at.
/// </summary>
internal sealed class WatchedDesktop(IDesktop inner) : IDesktop
{
    public ConcurrentQueue<string> Looks { get; } = new();

    public IReadOnlyList<MonitorInfo> Monitors() => inner.Monitors();

    public WindowSnapshot? ForegroundWindow() => inner.ForegroundWindow();

    public WindowSnapshot? WindowAt(PixelPoint point) => inner.WindowAt(point);

    public Task<ElementSnapshot?> ElementAtAsync(PixelPoint point, CancellationToken cancellationToken) => Look("elementAt", () => inner.ElementAtAsync(point, cancellationToken));

    public Task<ElementSnapshot?> FocusedElementAsync(CancellationToken cancellationToken) => Look("focused", () => inner.FocusedElementAsync(cancellationToken));

    public Task<string?> ReadValueAsync(ElementSnapshot element, CancellationToken cancellationToken) => Look("value", () => inner.ReadValueAsync(element, cancellationToken));

    public Task<bool?> ReadToggleAsync(ElementSnapshot element, CancellationToken cancellationToken) => Look("toggle", () => inner.ReadToggleAsync(element, cancellationToken));

    public Task<ScreenTextResult> ScreenTextAsync(CaptureArea area, WindowSnapshot window, RedactionPolicy policy, ExcludedApps excluded, CancellationToken cancellationToken) =>
        Look("screenText", () => inner.ScreenTextAsync(area, window, policy, excluded, cancellationToken));

    /// <summary>Names and frames only, as <see cref="WindowAt"/>: not a look into a program.</summary>
    public IReadOnlyList<ScreenWindow> WindowsOver(PixelRect area) => inner.WindowsOver(area);

    public Task<CapturedFrame?> CaptureAsync(CaptureArea area, WindowSnapshot window, CancellationToken cancellationToken) =>
        Look("capture", () => inner.CaptureAsync(area, window, cancellationToken));

    private Task<T> Look<T>(string what, Func<Task<T>> call)
    {
        Looks.Enqueue(what);
        return call();
    }
}
