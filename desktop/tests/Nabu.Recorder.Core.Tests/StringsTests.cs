using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Properties;
using Nabu.Recorder.Core.Settings;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// L10N-01 (ADR 0029, ADR 0085, docs/translating.md): every text the recorder shows is in Properties/Strings.resx, so it
/// can be translated. The windows' XAML and the app's code hold no text of their own; each English text is used; a
/// translation holds only texts the English file has, keeps their placeholders and is named after a real language.
/// </summary>
public sealed partial class StringsTests
{
    private static readonly string Desktop = Path.Combine(PrivacyTests.RepositoryRoot(), "desktop", "src");
    private static readonly string Resources = Path.Combine(Desktop, "Nabu.Recorder.Core", "Properties");

    [Fact]
    public void Every_english_text_has_a_value_and_is_used()
    {
        var english = Resx(Path.Combine(Resources, "Strings.resx"));
        var code = string.Join('\n', SourceFiles().Where(f => !f.EndsWith("Strings.resx", StringComparison.Ordinal)).Select(File.ReadAllText));

        english.Should().NotBeEmpty();
        english.Where(t => string.IsNullOrWhiteSpace(t.Value)).Select(t => t.Key).Should().BeEmpty("an empty text shows nothing");
        english.Keys.Where(name => !code.Contains("Strings." + name, StringComparison.Ordinal)).Should().BeEmpty("a text no window or message uses is not translated for nothing");
    }

    [Fact]
    public void Translations_match_the_english_texts()
    {
        var english = Resx(Path.Combine(Resources, "Strings.resx"));
        var problems = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Resources, "Strings.*.resx"))
        {
            var culture = Path.GetFileNameWithoutExtension(file)["Strings.".Length..];
            problems.AddRange(Problems(Path.GetFileName(file), culture, english, Resx(file)));
        }

        problems.Should().BeEmpty();
    }

    [Fact]
    public void The_check_finds_unknown_texts_lost_placeholders_empty_texts_and_unknown_languages()
    {
        var english = new Dictionary<string, string> { ["StatusRecording"] = "Recording. Press {0} to stop.", ["Save"] = "Save" };

        Problems("ok", "de", english, new Dictionary<string, string> { ["StatusRecording"] = "Aufnahme. {0} beendet sie.", ["Save"] = "Speichern" })
            .Should().BeEmpty();
        Problems("bad", "de", english, new Dictionary<string, string> { ["StatusRecording"] = "Aufnahme.", ["Gone"] = "Weg", ["Save"] = " " })
            .Should().HaveCount(3);
        Problems("bad", "xx-Nowhere", english, []).Should().ContainSingle();
    }

    [Fact]
    public void The_windows_hold_no_text_of_their_own()
    {
        var problems = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Desktop, "Nabu.Recorder.App"), "*.xaml"))
        {
            foreach (var attribute in XDocument.Load(file).Descendants().Attributes())
            {
                if (ShownAttributes.Contains(attribute.Name.LocalName) && attribute.Value.Length > 0 && !attribute.Value.StartsWith('{'))
                {
                    problems.Add($"{Path.GetFileName(file)}: {attribute.Name.LocalName}=\"{attribute.Value}\"");
                }
                else if (attribute.Value.Contains("StringFormat=", StringComparison.Ordinal) || attribute.Value.Contains("TargetNullValue='", StringComparison.Ordinal))
                {
                    problems.Add($"{Path.GetFileName(file)}: {attribute.Name.LocalName}=\"{attribute.Value}\" (format in the view model with a text of Strings)");
                }
            }
        }

        problems.Should().BeEmpty("every text a window shows comes from Strings, with x:Static");
    }

    [Fact]
    public void The_app_and_the_windows_code_build_no_sentences_of_their_own()
    {
        var files = Directory.EnumerateFiles(Path.Combine(Desktop, "Nabu.Recorder.App"), "*.cs")
            .Concat(Directory.EnumerateFiles(Path.Combine(Desktop, "Nabu.Recorder.Windows"), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var problems = new List<string>();
        foreach (var file in files)
        {
            var app = file.Contains("Nabu.Recorder.App", StringComparison.Ordinal);
            foreach (var (line, number) in File.ReadLines(file).Select((l, i) => (l.Trim(), i + 1)))
            {
                if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('['))
                {
                    continue;
                }

                // The app's code shows what it holds; the Windows layer shows text only through these.
                if ((app && Sentence().IsMatch(line)) || (!app && ShownInWindows().IsMatch(line)))
                {
                    problems.Add($"{Path.GetFileName(file)}({number}): {line}");
                }
            }
        }

        problems.Should().BeEmpty("text people see comes from Strings; logs and exceptions stay English");
    }

    [Fact]
    public void Each_capture_mode_has_a_name_from_the_texts()
    {
        CaptureModeNames.All().Select(o => o.Mode).Should().Equal(Enum.GetValues<CaptureMode>());
        CaptureModeNames.All().ToDictionary(o => o.Mode, o => o.Text).Should().BeEquivalentTo(new Dictionary<CaptureMode, string>
        {
            [CaptureMode.Window] = Strings.CaptureModeWindow,
            [CaptureMode.Monitor] = Strings.CaptureModeMonitor,
            [CaptureMode.Region] = Strings.CaptureModeRegion,
        });
    }

    private static readonly HashSet<string> ShownAttributes = new(StringComparer.Ordinal)
    {
        "Title", "Text", "Content", "Header", "ToolTip", "Tooltip", "NullText", "Description", "Label", "Hint",
        "AutomationProperties.Name", "AutomationProperties.HelpText",
    };

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(Desktop, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".xaml", StringComparison.Ordinal))
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static IEnumerable<string> Problems(string file, string culture, Dictionary<string, string> english, Dictionary<string, string> translated)
    {
        if (!IsCulture(culture))
        {
            yield return $"{file}: \"{culture}\" is not a language and region .NET knows (such as de, fr-CA or pt-BR).";
        }

        foreach (var (name, value) in translated)
        {
            if (!english.TryGetValue(name, out var source))
            {
                yield return $"{file}: \"{name}\" is not in the English file (it was renamed, or is no longer used).";
            }
            else if (string.IsNullOrWhiteSpace(value))
            {
                yield return $"{file}: \"{name}\" is empty; leave untranslated texts out, so the English one is shown.";
            }
            else if (!Placeholders(source).SetEquals(Placeholders(value)))
            {
                yield return $"{file}: \"{value}\" must keep the placeholders of \"{source}\".";
            }
        }
    }

    private static HashSet<string> Placeholders(string text) =>
        Placeholder().Matches(text).Select(m => m.Groups["index"].Value).ToHashSet(StringComparer.Ordinal);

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

    [GeneratedRegex(@"\{(?<index>\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();

    // A string literal with two words in it: "Sign in", $"Recording {x} stopped.".
    [GeneratedRegex(@"\$?""[^""]*[A-Za-z]+ [A-Za-z]+[^""]*""")]
    private static partial Regex Sentence();

    // What the Windows layer puts on the screen: a window's title or text, or a problem the app shows.
    [GeneratedRegex(@"(\b(Title|Text|Content|ToolTip)\s*=\s*\$?""[^""]+"")|(Problem\?\.Invoke\(this,\s*\$?"")")]
    private static partial Regex ShownInWindows();
}
