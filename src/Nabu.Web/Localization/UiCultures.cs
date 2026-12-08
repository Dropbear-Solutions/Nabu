using System.Globalization;
using System.Reflection;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-01 (ADR 0029): the languages Nabu's screens can be shown in: English (the neutral resources) and every language
/// whose translation was built into a satellite assembly (<c>{culture}/Nabu.Web.resources.dll</c>, made from
/// <c>SharedResource.{culture}.resx</c>). Adding a translation needs no code change.
/// </summary>
public static class UiCultures
{
    /// <summary>The language of the neutral resources and of every key.</summary>
    public const string Neutral = "en";

    public static IReadOnlyList<string> Available { get; } = Discover();

    private static string[] Discover()
    {
        var assembly = typeof(SharedResource).Assembly;
        var folder = Path.GetDirectoryName(assembly.Location) is { Length: > 0 } location ? location : AppContext.BaseDirectory;
        var satellite = assembly.GetName().Name + ".resources.dll";
        var translated = Directory.Exists(folder)
            ? Directory.EnumerateDirectories(folder)
                .Where(d => File.Exists(Path.Combine(d, satellite)))
                .Select(d => Path.GetFileName(d))
                .Where(IsCulture)
            : [];
        return [Neutral, .. translated.Where(c => !string.Equals(c, Neutral, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)];
    }

    private static bool IsCulture(string name)
    {
        try
        {
            return CultureInfo.GetCultureInfo(name, predefinedOnly: true) is not null;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    /// <summary>For tests: the neutral resources' language must be declared so English never looks for a satellite.</summary>
    internal static string? DeclaredNeutralLanguage =>
        typeof(SharedResource).Assembly.GetCustomAttribute<System.Resources.NeutralResourcesLanguageAttribute>()?.CultureName;
}
