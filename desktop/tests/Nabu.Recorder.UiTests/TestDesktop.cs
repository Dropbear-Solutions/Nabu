using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Nabu.Recorder.Core.Geometry;

namespace Nabu.Recorder.UiTests;

/// <summary>Starts the test app and drives it with synthetic input, as a person would with the mouse and keyboard.</summary>
internal static partial class TestDesktop
{
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint KeyUp = 0x0002;
    private const byte ControlKey = 0x11;

    public static string TestAppPath { get; } =
        typeof(TestDesktop).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "TestApp").Value!;

    /// <summary>Skips the test unless it runs on a Windows desktop.</summary>
    public static void RequireWindows() =>
        Assert.SkipUnless(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && Environment.UserInteractive, "The UI tests need an interactive Windows desktop.");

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

    public static async Task ClickAsync(PixelPoint point)
    {
        SetCursorPos(point.X, point.Y).Should().BeTrue();
        mouse_event(LeftDown, 0, 0, 0, 0);
        mouse_event(LeftUp, 0, 0, 0, 0);
        await Task.Delay(400, TestContext.Current.CancellationToken);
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
