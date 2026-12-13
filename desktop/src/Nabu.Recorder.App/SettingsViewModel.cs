using DevExpress.Mvvm;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Properties;
using Nabu.Recorder.Core.Settings;
using Nabu.Recorder.Windows;

namespace Nabu.Recorder.App;

/// <summary>
/// DSK-07, DSK-11 (ADR 0069): the person's settings. What the organisation's policy set is shown but cannot be changed;
/// the person can add excluded apps but not remove the defaults or the organisation's.
/// </summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private readonly RecorderHost _host;

    /// <summary>The server the person was given rather than chose, when they have not chosen one.</summary>
    private readonly Uri? _givenServer;

    public SettingsViewModel(RecorderHost host)
    {
        _host = host;
        var settings = host.Settings;
        var user = host.UserSettings;
        ServerUrl = settings.ServerUrl?.AbsoluteUri ?? user.ServerUrl ?? string.Empty;
        _givenServer = user.ServerUrl is null ? settings.ServerUrl : null;
        ServerUrlLocked = settings.ServerUrlLocked;
        StrictMode = settings.StrictMode;
        StrictModeLocked = settings.StrictModeLocked;
        CaptureMode = settings.CaptureMode;
        CaptureModeLocked = settings.CaptureModeLocked;
        StartStopHotkey = settings.StartStopHotkey.ToString();
        PauseHotkey = settings.PauseHotkey.ToString();
        ScreenshotHotkey = settings.ScreenshotHotkey.ToString();
        HotkeysLocked = settings.HotkeysLocked;
        MyExcludedApps = string.Join(Environment.NewLine, settings.UserExcludedApps);
        OtherExcludedApps = Texts.Format(Strings.SettingsAlwaysExcluded, string.Join(", ", settings.ExcludedApps.Entries.Except(settings.UserExcludedApps, StringComparer.OrdinalIgnoreCase)));
        OpenGuide = host.OpenGuideWhenReady;
        SaveCommand = new DelegateCommand<System.Windows.Window>(Save);
    }

    /// <summary>L10N-01: each mode with its name in the person's language; the list shows the name and keeps the mode.</summary>
    public static IReadOnlyList<CaptureModeOption> CaptureModes { get; } = CaptureModeNames.All();

    public string ServerUrl { get => GetValue<string>(); set => SetValue(value); }

    public bool ServerUrlLocked { get; }

    public bool StrictMode { get => GetValue<bool>(); set => SetValue(value); }

    public bool StrictModeLocked { get; }

    public CaptureMode CaptureMode { get => GetValue<CaptureMode>(); set => SetValue(value); }

    public bool CaptureModeLocked { get; }

    public string StartStopHotkey { get => GetValue<string>(); set => SetValue(value); }

    public string PauseHotkey { get => GetValue<string>(); set => SetValue(value); }

    public string ScreenshotHotkey { get => GetValue<string>(); set => SetValue(value); }

    public bool HotkeysLocked { get; }

    /// <summary>The apps the person excluded, one per line.</summary>
    public string MyExcludedApps { get => GetValue<string>(); set => SetValue(value); }

    /// <summary>The defaults and the organisation's entries, which the person cannot remove, as a line to show.</summary>
    public string OtherExcludedApps { get; }

    public bool OpenGuide { get => GetValue<bool>(); set => SetValue(value); }

    public string? Error { get => GetValue<string?>(); private set => SetValue(value); }

    public DelegateCommand<System.Windows.Window> SaveCommand { get; }

    private void Save(System.Windows.Window? window)
    {
        if (!ServerUrlLocked && !string.IsNullOrWhiteSpace(ServerUrl) && SettingsMerge.ServerUri(ServerUrl) is null)
        {
            Error = Strings.ErrorServerNotHttps;
            return;
        }

        foreach (var hotkey in new[] { StartStopHotkey, PauseHotkey, ScreenshotHotkey })
        {
            if (!HotkeysLocked && !Hotkey.TryParse(hotkey, out _))
            {
                Error = Texts.Format(Strings.ErrorHotkey, hotkey);
                return;
            }
        }

        var user = _host.UserSettings;
        _host.SaveUserSettings(user with
        {
            ServerUrl = ServerUrlLocked ? user.ServerUrl : OwnServer(ServerUrl),
            StrictMode = StrictModeLocked ? user.StrictMode : StrictMode,
            CaptureMode = CaptureModeLocked ? user.CaptureMode : CaptureMode,
            StartStopHotkey = HotkeysLocked ? user.StartStopHotkey : StartStopHotkey,
            PauseHotkey = HotkeysLocked ? user.PauseHotkey : PauseHotkey,
            ScreenshotHotkey = HotkeysLocked ? user.ScreenshotHotkey : ScreenshotHotkey,
            ExcludedApps = MyExcludedApps.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        });
        _host.OpenGuideWhenReady = OpenGuide;
        window?.Close();
    }

    /// <summary>
    /// DSK-11: the server the person chose, or null when they left the one they were given (the built-in default,
    /// <see cref="RecorderSettings.DefaultServerUrl"/>, or a policy's starting value) as it was, so that it is not saved as
    /// their choice and a later default still reaches them.
    /// </summary>
    private string? OwnServer(string text) =>
        string.IsNullOrWhiteSpace(text) || (_givenServer is not null && SettingsMerge.ServerUri(text) == _givenServer) ? null : text.Trim();
}
