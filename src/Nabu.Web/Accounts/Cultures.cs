using System.Globalization;

namespace Nabu.Web.Accounts;

/// <summary>USR-01: cultures a user can choose for dates and numbers.</summary>
public static class Cultures
{
    public const string Default = "en-GB";

    public static IReadOnlyList<CultureInfo> Supported { get; } =
    [
        .. new[]
        {
            "en-GB", "en-US", "en-AU", "en-CA", "en-IE", "en-NZ", "en-ZA",
            "da-DK", "de-DE", "es-ES", "fi-FI", "fr-FR", "it-IT", "ja-JP", "nb-NO", "nl-NL", "pl-PL", "pt-BR", "pt-PT", "sv-SE",
        }.Select(CultureInfo.GetCultureInfo).OrderBy(c => c.DisplayName, StringComparer.Ordinal),
    ];

    public static bool IsSupported(string? name) =>
        name is not null && Supported.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>USR-01: IANA time zones offered on the profile page.</summary>
public static class TimeZones
{
    public static IReadOnlyList<(string Id, string Name)> All { get; } = Load();

    public static bool IsSupported(string? id) => id is not null && All.Any(z => z.Id == id);

    private static List<(string Id, string Name)> Load()
    {
        var zones = new List<(string Id, string Name, TimeSpan Offset)>();
        foreach (var zone in TimeZoneInfo.GetSystemTimeZones())
        {
            var id = zone.HasIanaId ? zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : null;
            if (id is not null && zones.TrueForAll(z => z.Id != id))
            {
                zones.Add((id, $"(UTC{Format(zone.BaseUtcOffset)}) {id.Replace('_', ' ')}", zone.BaseUtcOffset));
            }
        }

        if (zones.TrueForAll(z => z.Id != "UTC"))
        {
            zones.Add(("UTC", "(UTC+00:00) UTC", TimeSpan.Zero));
        }

        return [.. zones.OrderBy(z => z.Offset).ThenBy(z => z.Id, StringComparer.Ordinal).Select(z => (z.Id, z.Name))];
    }

    private static string Format(TimeSpan offset) =>
        (offset < TimeSpan.Zero ? "-" : "+") + offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture);
}
