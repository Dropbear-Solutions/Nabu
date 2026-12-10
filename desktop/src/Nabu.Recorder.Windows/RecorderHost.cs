using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Properties;
using Nabu.Recorder.Core.Queue;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Core.Settings;
using Nabu.Recorder.Core.Upload;
using Nabu.Recorder.Windows.Desktop;
using Nabu.Recorder.Windows.Input;
using Nabu.Recorder.Windows.Policy;
using Nabu.Recorder.Windows.Shell;
using Nabu.Recorder.Windows.SignIn;

namespace Nabu.Recorder.Windows;

/// <summary>Why a recording did not start.</summary>
public enum StartOutcome
{
    Started,
    AlreadyRecording,

    /// <summary>No server is set: the person (or the organisation's policy) must set one.</summary>
    NoServer,

    /// <summary>The server is not Nabu, is too old, or has the desktop recorder turned off (<c>Features:DesktopUpload</c>).</summary>
    ServerRefuses,

    SignInNeeded,

    /// <summary>DSK-03: region mode, and the person closed the region picker (Esc) without choosing a region.</summary>
    NoRegion,
}

/// <summary>
/// DSK-01 to DSK-11 (ADR 0068): the recorder without its windows. It reads the settings and the organisation's policy,
/// signs in, starts and stops recordings (the hooks feed a <see cref="RecorderSession"/>), answers the hotkeys, and runs
/// the uploader in the background: after each recording, when the network comes back, and on the retry schedule. The
/// app (Nabu.Recorder.App) shows it; the UI tests drive it directly.
/// </summary>
public sealed partial class RecorderHost : IAsyncDisposable
{
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly OfflineQueue _queue;
    private readonly PolicyCache _policies;
    private readonly UserSettingsStore _userSettings;
    private readonly OidcSignIn _signIn;
    private readonly WindowsDesktop _desktop;
    private readonly InputHooks _hooks;
    private readonly Uploader _uploader;
    private readonly Dictionary<Uri, (HttpClient Http, RecordingApiClient Api)> _clients = [];
    private readonly SemaphoreSlim _uploadNow = new(0);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _uploading;
    private RecorderSession? _session;

    public RecorderHost(ILoggerFactory loggers, string? root = null)
    {
        ArgumentNullException.ThrowIfNull(loggers);
        root ??= OfflineQueue.DefaultRoot;
        _loggers = loggers;
        _logger = loggers.CreateLogger<RecorderHost>();
        _queue = new OfflineQueue(root);
        _policies = new PolicyCache(root);
        _userSettings = new UserSettingsStore(root);
        _signIn = new OidcSignIn(new TokenStore(root), loggers);
        _desktop = new WindowsDesktop();
        _hooks = new InputHooks();
        _hooks.HotkeyPressed += OnHotkey;
        _hooks.HotkeyUnavailable += (_, action) => Problem?.Invoke(this, Texts.Format(Strings.ProblemHotkeyTaken, HotkeyText(action)));
        _uploader = new Uploader(_queue, Client, TimeProvider.System, loggers.CreateLogger<Uploader>());
        _uploader.GuideReady += OnGuideReady;
        Settings = ReadSettings();
        _hooks.SetHotkeys(Hotkeys(Settings));
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        _uploading = Task.Run(() => UploadLoopAsync(_stopping.Token));
    }

    public RecorderSettings Settings { get; private set; }

    /// <summary>The person's own settings, as saved (without what the organisation's policy set).</summary>
    public SettingValues UserSettings => _userSettings.Load();

    public RecorderState State => _session?.State ?? RecorderState.Idle;

    /// <summary>Open each guide in the web editor when the server has made it (on unless the person turns it off).</summary>
    public bool OpenGuideWhenReady { get; set; } = true;

    public bool IsSignedIn => Settings.ServerUrl is { } server && _signIn.IsSignedIn(server);

    /// <summary>
    /// DSK-03: asks the person for the region to record, when a recording starts in region mode: the app shows
    /// <see cref="RegionPicker"/> on its interface thread, with the region chosen last time. Null answers mean the person
    /// cancelled; without a picker, a recording in region mode does not start.
    /// </summary>
    public Func<PixelRect?, CancellationToken, Task<CaptureArea?>>? ChooseRegion { get; set; }

    public event EventHandler? StateChanged;

    public event EventHandler<StepRecorded>? StepRecorded;

    public event EventHandler<GuideReady>? GuideReady;

    public event EventHandler? SignInNeeded;

    /// <summary>Something the person should know, in a sentence.</summary>
    public event EventHandler<string>? Problem;

    /// <summary>Saves the person's settings and applies them, with the organisation's policy over them.</summary>
    public void SaveUserSettings(SettingValues values)
    {
        _userSettings.Save(values);
        ReloadSettings();
    }

    public void ReloadSettings()
    {
        Settings = ReadSettings();
        _hooks.SetHotkeys(Hotkeys(Settings));
    }

    public async Task<SignInOutcome> SignInAsync(CancellationToken cancellationToken = default)
    {
        if (Settings.ServerUrl is not { } server)
        {
            return SignInOutcome.Failed;
        }

        var outcome = await _signIn.SignInAsync(server, cancellationToken);
        if (outcome == SignInOutcome.SignedIn)
        {
            _uploadNow.Release();
        }

        return outcome;
    }

    /// <summary>
    /// Signs out of the server: the tokens are forgotten and the session ends on the server. False when the server could
    /// not be reached to end the session (see <see cref="OidcSignIn.SignOutAsync"/>).
    /// </summary>
    public Task<bool> SignOutAsync(CancellationToken cancellationToken = default) =>
        Settings.ServerUrl is { } server ? _signIn.SignOutAsync(server, cancellationToken) : Task.FromResult(true);

    public async Task<StartOutcome> StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_session is not null)
            {
                return StartOutcome.AlreadyRecording;
            }

            if (Settings.ServerUrl is not { } server)
            {
                return StartOutcome.NoServer;
            }

            var client = Client(server);
            try
            {
                if (!(await client.GetServerInfoAsync(cancellationToken)).TakesDesktopRecordings)
                {
                    return StartOutcome.ServerRefuses;
                }
            }
            catch (RecordingApiException e) when (e.IsTransient)
            {
                // Offline: record now, upload later (DSK-06).
            }
            catch (RecordingApiException)
            {
                return StartOutcome.ServerRefuses;
            }

            if (!_signIn.IsSignedIn(server))
            {
                return StartOutcome.SignInNeeded;
            }

            RedactionPolicy policy;
            try
            {
                (policy, _) = await _policies.ResolveAsync(server, null, c => client.GetPolicyAsync(null, c), Settings.StrictMode, cancellationToken);
            }
            catch (RecordingApiException e)
            {
                return e.NeedsSignIn ? StartOutcome.SignInNeeded : StartOutcome.ServerRefuses;
            }

            var settings = Settings;
            if (settings.CaptureMode == CaptureMode.Region)
            {
                // DSK-03: the region is chosen now, for this recording, and offered again next time.
                if (ChooseRegion is not { } choose || await choose(_userSettings.LoadLastRegion(), cancellationToken) is not { } region)
                {
                    return StartOutcome.NoRegion;
                }

                settings = settings with { CaptureRegion = region };
                _userSettings.SaveLastRegion(region.Bounds);
            }

            var recording = await _queue.CreateAsync(server, null, DateTimeOffset.UtcNow, cancellationToken);
            var session = new RecorderSession(_desktop, _queue, recording, settings, policy, TimeProvider.System, _loggers.CreateLogger<RecorderSession>())
            {
                DoubleClickTime = WindowsDesktop.DoubleClickTime(),
                DoubleClickDistance = WindowsDesktop.DoubleClickDistance(),

                // CAP-13: the app's tray icon shows this as its tooltip, which is its name to UI Automation.
                OwnTrayIcon = Strings.AppName,
            };
            session.StepRecorded += (_, step) => StepRecorded?.Invoke(this, step);
            session.Start();
            _session = session;
            _hooks.Record(session.Post);
            LogStarted(_logger, recording.ClientId, policy.StrictMode);
        }
        finally
        {
            _gate.Release();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return StartOutcome.Started;
    }

    public void Pause()
    {
        if (_session is { State: RecorderState.Recording } session)
        {
            _hooks.Record(null);
            session.Pause();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Resume()
    {
        if (_session is { State: RecorderState.Paused } session)
        {
            session.Resume();
            _hooks.Record(session.Post);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Adds a step with a screenshot of the window in front, without a click.</summary>
    public void TakeScreenshot() => _session?.Post(new ScreenshotSignal(DateTimeOffset.UtcNow));

    /// <summary>Removes a step from the recording before it is uploaded.</summary>
    public Task DeleteStepAsync(Guid stepId, CancellationToken cancellationToken = default) =>
        _session?.DeleteStepAsync(stepId, cancellationToken) ?? Task.CompletedTask;

    /// <summary>Stops recording; the uploader sends the recording now, or when the server can be reached.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_session is not { } session)
            {
                return;
            }

            _hooks.Record(null);
            await session.StopAsync(cancellationToken);
            await session.DisposeAsync();
            _session = null;
            LogStopped(_logger, session.Recording.ClientId, session.Dropped);
        }
        finally
        {
            _gate.Release();
        }

        _uploadNow.Release();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The recordings waiting on this computer, for the app to show.</summary>
    public Task<IReadOnlyList<QueuedRecording>> WaitingAsync(CancellationToken cancellationToken = default) => _queue.ListAsync(cancellationToken);

    /// <summary>Discards a recording kept on this computer (one the server refused, or one the person does not want).</summary>
    public Task DiscardAsync(Guid recordingId, CancellationToken cancellationToken = default) => _queue.RemoveAsync(recordingId, cancellationToken);

    public void UploadNow() => _uploadNow.Release();

    public async ValueTask DisposeAsync()
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        await StopAsync();
        await _stopping.CancelAsync();
        try
        {
            await _uploading;
        }
        catch (OperationCanceledException)
        {
        }

        _hooks.Dispose();
        _desktop.Dispose();
        _signIn.Dispose();
        _queue.Dispose();
        foreach (var client in _clients.Values)
        {
            client.Http.Dispose();
        }

        _uploadNow.Dispose();
        _gate.Dispose();
        _stopping.Dispose();
    }

    private static RecorderSettings ReadSettings(SettingValues user) =>
        SettingsMerge.Merge(RegistryPolicy.Machine(), RegistryPolicy.User(), user);

    private static Dictionary<HotkeyAction, Hotkey> Hotkeys(RecorderSettings settings) => new()
    {
        [HotkeyAction.StartStop] = settings.StartStopHotkey,
        [HotkeyAction.Pause] = settings.PauseHotkey,
        [HotkeyAction.Screenshot] = settings.ScreenshotHotkey,
    };

    private RecorderSettings ReadSettings() => ReadSettings(_userSettings.Load());

    private RecordingApiClient Client(Uri server)
    {
        lock (_clients)
        {
            if (!_clients.TryGetValue(server, out var client))
            {
                var handler = new BearerTokenHandler(_signIn, server) { InnerHandler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) } };
                var http = new HttpClient(handler) { BaseAddress = server, Timeout = TimeSpan.FromMinutes(2) };
                client = (http, new RecordingApiClient(http));
                _clients[server] = client;
            }

            return client.Api;
        }
    }

    private async Task UploadLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UploadPass pass;
            try
            {
                pass = await _uploader.RunOnceAsync(cancellationToken);
            }
            catch (IOException e)
            {
                LogUploadFailed(_logger, e);
                pass = UploadPass.RetryLater;
            }

            if (pass == UploadPass.SignInNeeded)
            {
                SignInNeeded?.Invoke(this, EventArgs.Empty);
            }

            var wait = pass switch
            {
                // The server is making a guide: ask again shortly.
                UploadPass.Progress => TimeSpan.FromSeconds(5),
                UploadPass.RetryLater => _uploader.NextDelay,
                _ => Timeout.InfiniteTimeSpan,
            };
            await _uploadNow.WaitAsync(wait, cancellationToken);
        }
    }

    private void OnGuideReady(object? sender, GuideReady ready)
    {
        GuideReady?.Invoke(this, ready);
        if (OpenGuideWhenReady && Settings.ServerUrl is { } server && SameOrigin(server, ready.EditorUrl))
        {
            SystemBrowser.Open(ready.EditorUrl);
        }
    }

    /// <summary>Only an address on the server the recorder uploads to is opened.</summary>
    private static bool SameOrigin(Uri server, Uri address) =>
        address.IsAbsoluteUri && Uri.Compare(server, address, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private void OnNetworkChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            _uploadNow.Release();
        }
    }

    private async void OnHotkey(object? sender, HotkeyAction action)
    {
        try
        {
            switch (action)
            {
                case HotkeyAction.StartStop when State == RecorderState.Idle:
                    var outcome = await StartAsync();
                    if (outcome is not (StartOutcome.Started or StartOutcome.AlreadyRecording or StartOutcome.NoRegion))
                    {
                        Problem?.Invoke(this, outcome switch
                        {
                            StartOutcome.NoServer => Strings.StatusNoServer,
                            StartOutcome.SignInNeeded => Strings.StatusSignInFirst,
                            _ => Strings.StatusServerRefuses,
                        });
                    }

                    break;
                case HotkeyAction.StartStop:
                    await StopAsync();
                    break;
                case HotkeyAction.Pause when State == RecorderState.Paused:
                    Resume();
                    break;
                case HotkeyAction.Pause:
                    Pause();
                    break;
                case HotkeyAction.Screenshot:
                    TakeScreenshot();
                    break;
            }
        }
        catch (IOException e)
        {
            LogHotkeyFailed(_logger, action, e);
            Problem?.Invoke(this, Strings.ProblemDisk);
        }
    }

    /// <summary>L10N-01: what a hotkey does, to complete "Another program uses the hotkey to …".</summary>
    private static string HotkeyText(HotkeyAction action) => action switch
    {
        HotkeyAction.StartStop => Strings.HotkeyStartStop,
        HotkeyAction.Pause => Strings.HotkeyPause,
        _ => Strings.HotkeyScreenshot,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Recording {RecordingId} started (strict mode {StrictMode}).")]
    private static partial void LogStarted(ILogger logger, Guid recordingId, bool strictMode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Recording {RecordingId} stopped; {Dropped} input events were dropped.")]
    private static partial void LogStopped(ILogger logger, Guid recordingId, int dropped);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The upload could not read or write the queue.")]
    private static partial void LogUploadFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Action} hotkey failed.")]
    private static partial void LogHotkeyFailed(ILogger logger, HotkeyAction action, Exception exception);
}
