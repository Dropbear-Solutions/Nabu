using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Privacy;

namespace Nabu.Recorder.Core.Settings;

/// <summary>
/// DSK-11 (ADR 0069): the settings from one place. Every value is optional: what is not set is left to the next place.
/// The same names are used in the registry (<c>HKLM\Software\Policies\Nabu\Recorder</c>, the ADMX template), in the
/// person's own settings and in docs/desktop-recorder.md.
/// </summary>
public sealed record SettingValues
{
    /// <summary>The Nabu server, such as <c>https://nabu.example.com</c>.</summary>
    public string? ServerUrl { get; init; }

    /// <summary>
    /// For a policy: false makes its <see cref="ServerUrl"/> a default the person may change; true or not set locks it.
    /// Ignored in the person's own settings.
    /// </summary>
    public bool? LockServerUrl { get; init; }

    /// <summary>Process names added to the excluded apps (DSK-07). Lists only add: nothing removes a default or an organisation's entry.</summary>
    public IReadOnlyList<string>? ExcludedApps { get; init; }

    /// <summary>True: every recording is in strict mode. False or not set: the workspace and the person decide.</summary>
    public bool? StrictMode { get; init; }

    public CaptureMode? CaptureMode { get; init; }

    public string? StartStopHotkey { get; init; }

    public string? PauseHotkey { get; init; }

    public string? ScreenshotHotkey { get; init; }
}

/// <summary>Where a value came from: the person cannot change what an organisation's policy set.</summary>
public enum SettingSource
{
    Default,
    User,

    /// <summary>A policy for the person (<c>HKCU\Software\Policies\Nabu\Recorder</c>).</summary>
    UserPolicy,

    /// <summary>A policy for the computer (<c>HKLM\Software\Policies\Nabu\Recorder</c>), from Group Policy or Intune.</summary>
    MachinePolicy,
}

/// <summary>DSK-11: the settings the recorder runs with, and which of them an organisation locked.</summary>
public sealed record RecorderSettings
{
    /// <summary>
    /// DSK-11: the server the recorder uses when neither a policy nor the person names one. The person may change it, and
    /// a policy replaces it (locked, or as the starting value with <see cref="SettingValues.LockServerUrl"/> false).
    /// </summary>
    public static readonly Uri DefaultServerUrl = new("https://nabu.here/");

    public Uri? ServerUrl { get; init; }

    public bool ServerUrlLocked { get; init; }

    public required ExcludedApps ExcludedApps { get; init; }

    /// <summary>The entries the person added themselves, which they may remove again.</summary>
    public IReadOnlyList<string> UserExcludedApps { get; init; } = [];

    public bool StrictMode { get; init; }

    /// <summary>An organisation turned strict mode on: the person cannot turn it off.</summary>
    public bool StrictModeLocked { get; init; }

    public CaptureMode CaptureMode { get; init; } = CaptureMode.Window;

    public bool CaptureModeLocked { get; init; }

    /// <summary>
    /// DSK-03, DSK-04: in region mode, the part of the screen the person chose when the recording started, in physical
    /// pixels on the virtual screen, with its monitor's scale. Not a setting: the recorder sets it for one recording from
    /// the region picker, and a recording in region mode does not start without it.
    /// </summary>
    public CaptureArea? CaptureRegion { get; init; }

    public required Hotkey StartStopHotkey { get; init; }

    public required Hotkey PauseHotkey { get; init; }

    public required Hotkey ScreenshotHotkey { get; init; }

    public bool HotkeysLocked { get; init; }
}

/// <summary>
/// DSK-11 (ADR 0069): how the places combine: the computer's policy, then the person's policy, then the person's own
/// settings, then the defaults (the server <see cref="RecorderSettings.DefaultServerUrl"/>). A value a policy sets is locked. Lists only add, and strict mode only turns on, as for
/// the extension's managed configuration (ADR 0047). A value that is not valid (a server address that is not HTTPS, a
/// hotkey without Ctrl, Alt or Windows) is ignored, so the next place decides.
/// </summary>
public static class SettingsMerge
{
    public static RecorderSettings Merge(SettingValues? machinePolicy, SettingValues? userPolicy, SettingValues? user)
    {
        var sources = new (SettingValues Values, SettingSource Source)[]
        {
            (machinePolicy ?? new(), SettingSource.MachinePolicy),
            (userPolicy ?? new(), SettingSource.UserPolicy),
            (user ?? new(), SettingSource.User),
        };

        // A policy's server is locked unless the policy says otherwise; an unlocked one comes after the person's choice.
        var serverOrder = sources.Where(s => !IsPolicy(s.Source) || s.Values.LockServerUrl != false)
            .Concat(sources.Where(s => IsPolicy(s.Source) && s.Values.LockServerUrl == false).Select(s => (s.Values, SettingSource.Default)))
            .ToArray();
        var (server, serverSource) = First(serverOrder, v => ServerUri(v.ServerUrl));
        var (capture, captureSource) = FirstValue(sources, v => v.CaptureMode is { } mode && Enum.IsDefined(mode) ? mode : (CaptureMode?)null);
        var (startStop, startStopSource) = First(sources, v => ParseHotkey(v.StartStopHotkey));
        var (pause, pauseSource) = First(sources, v => ParseHotkey(v.PauseHotkey));
        var (screenshot, screenshotSource) = First(sources, v => ParseHotkey(v.ScreenshotHotkey));
        var policyStrict = sources.Any(s => IsPolicy(s.Source) && s.Values.StrictMode == true);
        var userExcluded = (user?.ExcludedApps ?? []).Select(ExcludedApps.Normalize).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(ExcludedApps.MaxEntries).ToList();
        var policyExcluded = sources.Where(s => IsPolicy(s.Source)).SelectMany(s => s.Values.ExcludedApps ?? []).Take(ExcludedApps.MaxEntries);

        return new RecorderSettings
        {
            ServerUrl = server ?? RecorderSettings.DefaultServerUrl,
            ServerUrlLocked = server is not null && IsPolicy(serverSource),
            ExcludedApps = ExcludedApps.WithDefaults(policyExcluded.Concat(userExcluded)),
            UserExcludedApps = userExcluded,
            StrictMode = policyStrict || user?.StrictMode == true,
            StrictModeLocked = policyStrict,
            CaptureMode = capture ?? CaptureMode.Window,
            CaptureModeLocked = IsPolicy(captureSource),
            StartStopHotkey = startStop ?? Hotkey.DefaultStartStop,
            PauseHotkey = pause ?? Hotkey.DefaultPause,
            ScreenshotHotkey = screenshot ?? Hotkey.DefaultScreenshot,
            HotkeysLocked = IsPolicy(startStopSource) || IsPolicy(pauseSource) || IsPolicy(screenshotSource),
        };
    }

    /// <summary>A server address the recorder may use: absolute HTTPS (or HTTP to this computer, for testing), with no query.</summary>
    public static Uri? ServerUri(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var secure = uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
        if (!secure || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
    }

    private static Hotkey? ParseHotkey(string? text) => Hotkey.TryParse(text, out var hotkey) ? hotkey : null;

    private static bool IsPolicy(SettingSource source) => source is SettingSource.MachinePolicy or SettingSource.UserPolicy;

    private static (T? Value, SettingSource Source) First<T>((SettingValues Values, SettingSource Source)[] sources, Func<SettingValues, T?> read)
        where T : class
    {
        foreach (var (values, source) in sources)
        {
            if (read(values) is { } value)
            {
                return (value, source);
            }
        }

        return (null, SettingSource.Default);
    }

    private static (T? Value, SettingSource Source) FirstValue<T>((SettingValues Values, SettingSource Source)[] sources, Func<SettingValues, T?> read)
        where T : struct
    {
        foreach (var (values, source) in sources)
        {
            if (read(values) is { } value)
            {
                return (value, source);
            }
        }

        return (null, SettingSource.Default);
    }
}
