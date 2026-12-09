using Microsoft.Win32;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Settings;

namespace Nabu.Recorder.Windows.Policy;

/// <summary>
/// DSK-11 (ADR 0069): the organisation's policy for the recorder, from <c>Software\Policies\Nabu\Recorder</c> in
/// <c>HKEY_LOCAL_MACHINE</c> (the computer) and <c>HKEY_CURRENT_USER</c> (the person), where Group Policy (with the ADMX
/// template in desktop/policy) and Intune (with the same template, or a configuration profile that writes these
/// values) put it. A value of the wrong type is ignored. The recorder only reads the key; standard users cannot write
/// to it.
/// </summary>
public static class RegistryPolicy
{
    public const string KeyPath = @"Software\Policies\Nabu\Recorder";

    public const string ExcludedAppsKey = "ExcludedApps";

    public static SettingValues? Machine() => Read(Registry.LocalMachine);

    public static SettingValues? User() => Read(Registry.CurrentUser);

    /// <summary>The policy under <paramref name="hive"/>, or null when there is none.</summary>
    public static SettingValues? Read(RegistryKey hive)
    {
        ArgumentNullException.ThrowIfNull(hive);
        using var key = hive.OpenSubKey(KeyPath, writable: false);
        if (key is null)
        {
            return null;
        }

        return new SettingValues
        {
            ServerUrl = Text(key, "ServerUrl"),
            LockServerUrl = Flag(key, "LockServerUrl"),
            ExcludedApps = ExcludedApps(key),
            StrictMode = Flag(key, "StrictMode"),
            CaptureMode = Enum.TryParse<CaptureMode>(Text(key, "CaptureMode"), ignoreCase: true, out var mode) && Enum.IsDefined(mode) ? mode : null,
            StartStopHotkey = Text(key, "StartStopHotkey"),
            PauseHotkey = Text(key, "PauseHotkey"),
            ScreenshotHotkey = Text(key, "ScreenshotHotkey"),
        };
    }

    private static string? Text(RegistryKey key, string name) =>
        Kind(key, name) is RegistryValueKind.String or RegistryValueKind.ExpandString ? key.GetValue(name) as string : null;

    private static bool? Flag(RegistryKey key, string name) =>
        Kind(key, name) == RegistryValueKind.DWord && key.GetValue(name) is int value ? value != 0 : null;

    /// <summary>The value's type, or null when it is not set (GetValueKind throws for a missing value).</summary>
    private static RegistryValueKind? Kind(RegistryKey key, string name)
    {
        try
        {
            return key.GetValueKind(name);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>The ADMX list writes one value per app under the ExcludedApps key; a multi-string value works too.</summary>
    private static List<string>? ExcludedApps(RegistryKey key)
    {
        var apps = new List<string>();
        if (Kind(key, ExcludedAppsKey) == RegistryValueKind.MultiString && key.GetValue(ExcludedAppsKey) is string[] multi)
        {
            apps.AddRange(multi);
        }

        using var list = key.OpenSubKey(ExcludedAppsKey, writable: false);
        if (list is not null)
        {
            apps.AddRange(list.GetValueNames().Select(name => Text(list, name)).OfType<string>());
        }

        return apps.Count > 0 ? apps : null;
    }
}
