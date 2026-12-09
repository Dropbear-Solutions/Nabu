using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DevExpress.Mvvm;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Windows;
using Nabu.Recorder.Windows.SignIn;

namespace Nabu.Recorder.App;

/// <summary>A recorded step in the preview, with its screenshot's thumbnail.</summary>
public sealed class StepItem(Guid id, string text, BitmapSource? thumbnail)
{
    public Guid Id { get; } = id;

    public string Text { get; } = text;

    public BitmapSource? Thumbnail { get; } = thumbnail;
}

/// <summary>
/// DSK-01 (ADR 0068): what the tray menu, the main window and the recording indicator show and do. Commands go to the
/// <see cref="RecorderHost"/>; its events come back on the interface thread.
/// </summary>
public sealed class MainViewModel : ViewModelBase
{
    private readonly RecorderHost _host;
    private readonly Dispatcher _dispatcher;
    private RecordingIndicator? _indicator;

    public MainViewModel(RecorderHost host, Dispatcher dispatcher, Func<Task> exit)
    {
        _host = host;
        _dispatcher = dispatcher;
        StartStopCommand = new AsyncCommand(StartStopAsync);
        PauseCommand = new DelegateCommand(PauseResume, () => _host.State != RecorderState.Idle);
        ScreenshotCommand = new DelegateCommand(_host.TakeScreenshot, () => _host.State == RecorderState.Recording);
        SignInCommand = new AsyncCommand(SignInAsync);
        SignOutCommand = new AsyncCommand(SignOutAsync);
        SettingsCommand = new DelegateCommand(OpenSettings);
        DeleteStepCommand = new AsyncCommand<StepItem>(DeleteStepAsync);
        ShowCommand = new DelegateCommand(() => System.Windows.Application.Current.MainWindow?.Show());
        ExitCommand = new AsyncCommand(exit);

        _host.StateChanged += (_, _) => _dispatcher.BeginInvoke(Refresh);
        _host.StepRecorded += (_, step) => _dispatcher.BeginInvoke(() => Steps.Add(Item(step)));
        _host.Problem += (_, message) => _dispatcher.BeginInvoke(() => Status = message);
        _host.SignInNeeded += (_, _) => _dispatcher.BeginInvoke(() => Status = "Sign in to Nabu again to upload your recordings.");
        _host.GuideReady += (_, _) => _dispatcher.BeginInvoke(() => Status = "Your guide is ready in Nabu.");
        Refresh();
    }

    public ObservableCollection<StepItem> Steps { get; } = [];

    public string Status
    {
        get => GetValue<string>();
        set => SetValue(value);
    }

    public string StartStopText
    {
        get => GetValue<string>();
        private set => SetValue(value);
    }

    public string PauseText
    {
        get => GetValue<string>();
        private set => SetValue(value);
    }

    public string? ServerText
    {
        get => GetValue<string?>();
        private set => SetValue(value);
    }

    public bool IsSignedIn
    {
        get => GetValue<bool>();
        private set => SetValue(value);
    }

    public bool IsRecording
    {
        get => GetValue<bool>();
        private set => SetValue(value);
    }

    public AsyncCommand StartStopCommand { get; }

    public DelegateCommand PauseCommand { get; }

    public DelegateCommand ScreenshotCommand { get; }

    public AsyncCommand SignInCommand { get; }

    public AsyncCommand SignOutCommand { get; }

    public DelegateCommand SettingsCommand { get; }

    public AsyncCommand<StepItem> DeleteStepCommand { get; }

    public DelegateCommand ShowCommand { get; }

    public AsyncCommand ExitCommand { get; }

    private async Task StartStopAsync()
    {
        if (_host.State != RecorderState.Idle)
        {
            await _host.StopAsync();
            Status = "Recording stopped. It is uploaded now, or as soon as Nabu can be reached.";
            return;
        }

        Steps.Clear();
        Status = await _host.StartAsync() switch
        {
            StartOutcome.Started => $"Recording. Press {_host.Settings.StartStopHotkey} to stop.",
            StartOutcome.NoServer => "Set your Nabu server in the settings first.",
            StartOutcome.SignInNeeded => "Sign in to Nabu before recording.",
            StartOutcome.ServerRefuses => "This Nabu server does not take desktop recordings. Ask your administrator.",
            StartOutcome.NoRegion => "Recording did not start: no region was chosen.",
            _ => Status,
        };
    }

    private void PauseResume()
    {
        if (_host.State == RecorderState.Paused)
        {
            _host.Resume();
        }
        else
        {
            _host.Pause();
        }
    }

    private async Task SignInAsync()
    {
        Status = "Sign in in your browser…";
        Status = await _host.SignInAsync() switch
        {
            SignInOutcome.SignedIn => "Signed in.",
            SignInOutcome.Cancelled => "Sign-in was cancelled.",
            _ => "Sign-in failed. Check the server address and try again.",
        };
        Refresh();
    }

    private async Task SignOutAsync()
    {
        Status = await _host.SignOutAsync()
            ? "Signed out."
            : "Signed out on this computer. Nabu could not be reached to end the session: it ends on its own, or on your Sessions page.";
        Refresh();
    }

    private async Task DeleteStepAsync(StepItem? step)
    {
        if (step is null)
        {
            return;
        }

        await _host.DeleteStepAsync(step.Id);
        Steps.Remove(step);
    }

    private void OpenSettings()
    {
        var window = new SettingsWindow { DataContext = new SettingsViewModel(_host), Owner = System.Windows.Application.Current.MainWindow?.IsVisible == true ? System.Windows.Application.Current.MainWindow : null };
        window.ShowDialog();
        Refresh();
    }

    private void Refresh()
    {
        var state = _host.State;
        IsRecording = state != RecorderState.Idle;
        StartStopText = IsRecording ? "Stop recording" : "Start recording";
        PauseText = state == RecorderState.Paused ? "Resume" : "Pause";
        ServerText = _host.Settings.ServerUrl?.Host;
        IsSignedIn = _host.IsSignedIn;
        PauseCommand.RaiseCanExecuteChanged();
        ScreenshotCommand.RaiseCanExecuteChanged();

        if (IsRecording && _indicator is null)
        {
            _indicator = new RecordingIndicator { DataContext = this };
            _indicator.Show();
        }
        else if (!IsRecording && _indicator is not null)
        {
            _indicator.Close();
            _indicator = null;
        }
    }

    private static StepItem Item(StepRecorded step)
    {
        BitmapSource? thumbnail = null;
        if (step.Png is { Length: > 0 } png)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 240;
            image.StreamSource = new MemoryStream(png);
            image.EndInit();
            image.Freeze();
            thumbnail = image;
        }

        return new StepItem(step.Step.Id, StepSummary.Describe(step.Step.Event), thumbnail);
    }
}
