using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Nabu.UnitTests.Localization;

/// <summary>
/// L10N-01 (ADR 0029, docs/translating.md): a translation, made by hand or downloaded from Crowdin or Weblate, holds
/// only texts the English file has, keeps every placeholder of each, and is named after a real language. A wrong
/// placeholder would throw when the text is shown; an unknown key would never be shown.
/// </summary>
public sealed partial class TranslationFilesTests
{
    private static readonly string Root = FindRoot();

    [Fact]
    public void Server_and_script_translations_match_the_English_texts()
    {
        var resources = Path.Combine(Root, "src", "Nabu.Web", "Resources");
        var problems = new List<string>();
        foreach (var english in new[] { "SharedResource", "ClientResource" })
        {
            var keys = Resx(Path.Combine(resources, english + ".resx")).Keys.ToHashSet(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(resources, english + ".*.resx"))
            {
                var culture = Path.GetFileNameWithoutExtension(file)[(english.Length + 1)..];
                problems.AddRange(Problems(Path.GetFileName(file), culture, keys, Resx(file)));
            }
        }

        problems.Should().BeEmpty();
    }

    [Fact]
    public void Extension_translations_match_the_English_messages()
    {
        var locales = Path.Combine(Root, "src", "extension", "public", "_locales");
        var english = Messages(Path.Combine(locales, "en", "messages.json"));
        var problems = new List<string>();
        foreach (var folder in Directory.EnumerateDirectories(locales).Where(d => Path.GetFileName(d) != "en"))
        {
            var name = Path.GetFileName(folder);
            var translated = Messages(Path.Combine(folder, "messages.json"));
            problems.AddRange(Problems($"_locales/{name}", name.Replace('_', '-'), english.Keys.ToHashSet(StringComparer.Ordinal), translated, english));
        }

        problems.Should().BeEmpty();
    }

    [Fact]
    public void The_checks_find_unknown_texts_lost_placeholders_and_unknown_languages()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { "Saved {0} of {1}.", "Close" };
        Problems("ok", "de", keys, new Dictionary<string, string> { ["Saved {0} of {1}."] = "{1}: {0} gespeichert.", ["Close"] = "Schließen" })
            .Should().BeEmpty("placeholders may change places");
        Problems("bad", "de", keys, new Dictionary<string, string> { ["Saved {0} of {1}."] = "{0} gespeichert.", ["Gone"] = "Weg", ["Close"] = " " })
            .Should().HaveCount(3);
        Problems("bad", "xx-Nowhere", keys, new Dictionary<string, string>()).Should().ContainSingle();
    }

    private static IEnumerable<string> Problems(
        string file, string culture, HashSet<string> keys, Dictionary<string, string> translated, Dictionary<string, string>? english = null)
    {
        if (!IsCulture(culture))
        {
            yield return $"{file}: \"{culture}\" is not a language and region .NET knows (such as de, fr-CA or pt-BR).";
        }

        foreach (var (key, value) in translated)
        {
            if (!keys.Contains(key))
            {
                yield return $"{file}: \"{key}\" is not in the English file (its English text changed, or it is no longer used).";
            }
            else if (string.IsNullOrWhiteSpace(value))
            {
                yield return $"{file}: \"{key}\" is empty; leave untranslated texts out, so the English one is shown.";
            }
            else if (!Placeholders(english?[key] ?? key).SetEquals(Placeholders(value)))
            {
                yield return $"{file}: \"{value}\" must keep the placeholders of \"{english?[key] ?? key}\".";
            }
        }
    }

    private static HashSet<string> Placeholders(string text) =>
        PlaceholderPattern().Matches(text).Select(m => m.Groups["name"].Value.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

    // {0}, {1:N0} and {2,5} in .NET and script texts; $COUNT$ and $1 in the extension's messages.
    [GeneratedRegex(@"\{(?<name>\d+)(?:[,:][^}]*)?\}|\$(?<name>[A-Za-z_][A-Za-z0-9_]*)\$|\$(?<name>\d)")]
    private static partial Regex PlaceholderPattern();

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

    private static Dictionary<string, string> Resx(string path) =>
        XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static Dictionary<string, string> Messages(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetProperty("message").GetString() ?? string.Empty, StringComparer.Ordinal);
    }

    private static string FindRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Nabu.sln")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (with Nabu.sln) was not found.");
    }
}
