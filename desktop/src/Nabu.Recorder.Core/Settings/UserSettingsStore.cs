using System.Text.Json;
using System.Text.Json.Serialization;
using Nabu.Recorder.Core.Geometry;

namespace Nabu.Recorder.Core.Settings;

/// <summary>
/// DSK-11: the person's own settings, in <c>settings.json</c> under the recorder's folder in the local application data
/// (<c>%LOCALAPPDATA%\Nabu\Recorder</c>). A file that cannot be read counts as no settings: the defaults and the
/// organisation's policy still apply. What a policy set is never written here. DSK-03: the region chosen last time in
/// region mode is kept beside it, in <c>last-region.txt</c>; it is not a setting a policy could set, as it depends on
/// the computer's monitors.
/// </summary>
public sealed class UserSettingsStore(string root)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Path { get; } = System.IO.Path.Combine(root, "settings.json");

    public SettingValues Load()
    {
        try
        {
            return File.Exists(Path) ? JsonSerializer.Deserialize<SettingValues>(File.ReadAllBytes(Path), Json) ?? new() : new();
        }
        catch (JsonException)
        {
            return new();
        }
        catch (IOException)
        {
            return new();
        }
    }

    /// <summary>Saves the settings, without <see cref="SettingValues.LockServerUrl"/>, which only a policy sets.</summary>
    public void Save(SettingValues values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Directory.CreateDirectory(root);
        var temporary = Path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(values with { LockServerUrl = null }, Json));
        File.Move(temporary, Path, overwrite: true);
    }

    /// <summary>
    /// DSK-03: the region chosen the last time a recording started in region mode, in physical pixels on the virtual
    /// screen; the region picker shows it, and Enter keeps it. Null when there is none or the file cannot be read.
    /// </summary>
    public PixelRect? LoadLastRegion()
    {
        try
        {
            return File.Exists(LastRegionPath) && PixelRect.TryParse(File.ReadAllText(LastRegionPath), out var region) ? region : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void SaveLastRegion(PixelRect region)
    {
        Directory.CreateDirectory(root);
        var temporary = LastRegionPath + ".tmp";
        File.WriteAllText(temporary, region.Format());
        File.Move(temporary, LastRegionPath, overwrite: true);
    }

    private string LastRegionPath => System.IO.Path.Combine(root, "last-region.txt");
}
