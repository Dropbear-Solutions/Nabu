using Microsoft.Extensions.Configuration;

namespace Nabu.Infrastructure.Configuration;

/// <summary>
/// Settings that the v1 brief renamed. The old names still work so that installs upgrade without a change: while an
/// old name is set it is used instead of the new one, because <c>appsettings.json</c> ships the new names with their
/// defaults and only an operator sets an old name. The server warns at start-up for each one it finds.
/// </summary>
public static class OldSettingNames
{
    /// <summary>Each old name, with the name that replaces it.</summary>
    public static IReadOnlyList<(string Old, string New)> All { get; } =
    [
        ("Storage:RootPath", "Storage:LocalDisk:RootPath"),
        ("Storage:AzureBlob:ServiceUri", "Storage:AzureBlob:AccountUrl"),
        ("OpenTelemetry:Enabled", "Telemetry:Enabled"),
        ("OpenTelemetry:ServiceName", "Telemetry:ServiceName"),
    ];

    /// <summary>The old names that <paramref name="configuration"/> sets.</summary>
    public static IEnumerable<(string Old, string New)> InUse(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return All.Where(name => !string.IsNullOrWhiteSpace(configuration[name.Old]));
    }
}
