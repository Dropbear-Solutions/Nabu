using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nabu.Recorder.Core.Settings;

/// <summary>
/// DSK-11: the person's own settings, in <c>settings.json</c> under the recorder's folder in the local application data
/// (<c>%LOCALAPPDATA%\Nabu\Recorder</c>). A file that cannot be read counts as no settings: the defaults and the
/// organisation's policy still apply. What a policy set is never written here.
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
}
