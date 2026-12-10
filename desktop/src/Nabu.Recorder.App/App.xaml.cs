using System.Diagnostics.CodeAnalysis;
using System.Windows;
using DevExpress.Xpf.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Nabu.Recorder.Windows;
using Nabu.Recorder.Windows.Desktop;

namespace Nabu.Recorder.App;

/// <summary>
/// DSK-01, DSK-14 (ADR 0068): the recorder lives in the notification area. One copy runs per Windows account; starting
/// it again shows the running one's window.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "WPF owns the application's lifetime; the host is disposed in ExitAsync and the handles in OnExit.")]
public partial class App : System.Windows.Application
{
    private Mutex? _single;
    private EventWaitHandle? _show;
    private IDisposable? _ownWindows;
    private RecorderHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Nabu.Recorder.Show");
        _single = new Mutex(initiallyOwned: true, @"Local\Nabu.Recorder", out var first);
        if (!first)
        {
            _show.Set();
            Shutdown();
            return;
        }

        base.OnStartup(e);

        // CAP-13 (ADR 0085): every window of the recorder, its tray menu and drop-down lists too, is never in a capture.
        _ownWindows = DisplaySettings.ExcludeOwnWindowsFromCapture();
        ApplicationThemeHelper.ApplicationThemeName = UsesLightTheme() ? "Win11Light" : "Win11Dark";
        _host = new RecorderHost(NullLoggerFactory.Instance)
        {
            // DSK-03: in region mode, the person drags the region on the interface thread when a recording starts.
            ChooseRegion = (last, cancellationToken) => Dispatcher.InvokeAsync(() => RegionPicker.PickAsync(last, cancellationToken)).Task.Unwrap(),
        };
        var window = new MainWindow { DataContext = new MainViewModel(_host, Dispatcher, ExitAsync) };
        MainWindow = window;
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.BeginInvoke(window.Show), null, Timeout.Infinite, executeOnlyOnce: false);
        if (_host.Settings.ServerUrl is null || !_host.IsSignedIn)
        {
            window.Show();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _ownWindows?.Dispose();
        _single?.Dispose();
        _show?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Stops a recording that runs (it stays queued on disk), removes the hooks and hotkeys, and ends the app.</summary>
    private async Task ExitAsync()
    {
        if (_host is { } host)
        {
            _host = null;
            await host.DisposeAsync();
        }

        Shutdown();
    }

    /// <summary>Follows the person's Windows colour setting.</summary>
    private static bool UsesLightTheme() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is not 0;
}
