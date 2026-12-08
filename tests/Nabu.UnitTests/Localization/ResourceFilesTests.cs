using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Nabu.UnitTests.Localization;

/// <summary>
/// L10N-01 (ADR 0029): the English resource files list exactly the text the code uses, with the English text as both
/// key and value, so translators see every string and nothing stale. Server text is <c>L["…"]</c> (or <c>l["…"]</c>)
/// in C# and Razor, and <c>[Display(Name = "…")]</c> and <c>ErrorMessage = "…"</c> in page models; script text is
/// <c>t('…')</c>.
/// <para>
/// After adding or changing text, rewrite the files with
/// <c>NABU_UPDATE_RESOURCES=1 dotnet test tests/Nabu.UnitTests --filter ResourceFilesTests</c>.
/// </para>
/// </summary>
public sealed partial class ResourceFilesTests
{
    private const string UpdateVariable = "NABU_UPDATE_RESOURCES";

    private static readonly string Root = FindRoot();

    [Fact]
    public void The_server_resource_file_lists_every_text_the_server_shows() =>
        Check(Path.Combine(Root, "src", "Nabu.Web", "Resources", "SharedResource.resx"), ServerKeys(out var errors), errors);

    [Fact]
    public void The_client_resource_file_lists_every_text_scripts_show() =>
        Check(Path.Combine(Root, "src", "Nabu.Web", "Resources", "ClientResource.resx"), ClientKeys(out var errors), errors);

    [Fact]
    public void Keys_are_found_in_every_form_the_code_writes_them()
    {
        ServerKeysIn("""@L["Save"] L["It's \"done\"\n"] l["Lower {0}", n] @L.Html("As <b>{0}</b>", x) [Display(Name = "Time zone")] ErrorMessage = "Enter a name." """, [])
            .Should().BeEquivalentTo("Save", "It's \"done\"\n", "Lower {0}", "As <b>{0}</b>", "Time zone", "Enter a name.");
        ClientKeysIn("""t('Saved') nabu.t("Couldn't save") t('It\'s {0}', x) format(t('A…'))""", [])
            .Should().BeEquivalentTo("Saved", "Couldn't save", "It's {0}", "A…");

        var errors = new List<string>();
        ServerKeysIn("L[$\"Hi {name}\"]", errors);
        ClientKeysIn("t(`Hi ${name}`)", errors);
        errors.Should().HaveCount(2, "a key must be a literal, or the resource file cannot list it");
    }

    private static void Check(string resx, SortedSet<string> keys, List<string> errors)
    {
        errors.Should().BeEmpty();

        // Resource names are case-insensitive: "By {0}" and "by {0}" would be one resource, and one text would be lost.
        keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => string.Join(" / ", g))
            .Should().BeEmpty("keys that differ only in case collide in a resource file; reword one of them");
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            Write(resx, keys);
            return;
        }

        var entries = File.Exists(resx) ? Read(resx) : [];
        var missing = keys.Where(k => !entries.ContainsKey(k)).ToList();
        var unused = entries.Keys.Where(k => !keys.Contains(k)).ToList();
        var changed = entries.Where(e => keys.Contains(e.Key) && e.Value != e.Key).Select(e => e.Key).ToList();
        var problems = new StringBuilder();
        Append(problems, "Missing from", resx, missing);
        Append(problems, "No longer used but still in", resx, unused);
        Append(problems, "English value differs from its key in", resx, changed);
        problems.ToString().Should().BeEmpty($"the English resource file must match the code; run with {UpdateVariable}=1 to rewrite it");
    }

    private static void Append(StringBuilder problems, string what, string resx, List<string> keys)
    {
        if (keys.Count > 0)
        {
            problems.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{what} {Path.GetFileName(resx)} ({keys.Count}):");
            foreach (var key in keys)
            {
                problems.AppendLine("  " + key.Replace("\n", "\\n", StringComparison.Ordinal));
            }
        }
    }

    private static SortedSet<string> ServerKeys(out List<string> errors)
    {
        errors = [];
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var project in new[] { "Nabu.Web", "Nabu.Infrastructure", "Nabu.Core" })
        {
            foreach (var file in SourceFiles(Path.Combine(Root, "src", project), "*.cs", "*.cshtml"))
            {
                var fileErrors = new List<string>();
                // [Display] and ErrorMessage are localised for page models (and the default messages in Localization) only;
                // options validation messages are for operators.
                var annotations = new[] { "Pages", "Localization" }.Any(folder =>
                    !Path.GetRelativePath(Path.Combine(Root, "src", "Nabu.Web", folder), file).StartsWith("..", StringComparison.Ordinal));
                keys.UnionWith(ServerKeysIn(File.ReadAllText(file), fileErrors, annotations));
                errors.AddRange(fileErrors.Select(e => $"{Path.GetRelativePath(Root, file)}: {e}"));
            }
        }

        return keys;
    }

    private static SortedSet<string> ClientKeys(out List<string> errors)
    {
        errors = [];
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in SourceFiles(Path.Combine(Root, "src", "Nabu.Web", "wwwroot", "js"), "*.js"))
        {
            var fileErrors = new List<string>();
            keys.UnionWith(ClientKeysIn(File.ReadAllText(file), fileErrors));
            errors.AddRange(fileErrors.Select(e => $"{Path.GetRelativePath(Root, file)}: {e}"));
        }

        return keys;
    }

    internal static List<string> ServerKeysIn(string source, List<string> errors, bool annotations = true)
    {
        foreach (Match match in InterpolatedServerKey().Matches(source))
        {
            errors.Add($"a localised key must be a plain string literal: {match.Value}");
        }

        Regex[] patterns = annotations ? [ServerKey(), DisplayName(), ErrorMessage()] : [ServerKey()];
        return [.. patterns
            .SelectMany(pattern => pattern.Matches(source))
            .Select(match => Unescape(match.Groups["text"].Value))];
    }

    internal static List<string> ClientKeysIn(string source, List<string> errors)
    {
        foreach (Match match in TemplateClientKey().Matches(source))
        {
            errors.Add($"a localised key must be a plain string literal: {match.Value}");
        }

        return [.. new[] { SingleQuotedClientKey(), DoubleQuotedClientKey() }
            .SelectMany(pattern => pattern.Matches(source))
            .Select(match => Unescape(match.Groups["text"].Value))];
    }

    /// <summary>C# and JavaScript escapes inside a string literal.</summary>
    private static string Unescape(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i == text.Length - 1)
            {
                result.Append(text[i]);
                continue;
            }

            var next = text[++i];
            switch (next)
            {
                case 'n': result.Append('\n'); break;
                case 'r': result.Append('\r'); break;
                case 't': result.Append('\t'); break;
                case '0': result.Append('\0'); break;
                case 'u' when i + 4 < text.Length:
                    result.Append((char)Convert.ToInt32(text.Substring(i + 1, 4), 16));
                    i += 4;
                    break;
                default:
                    // \\, \", \' and any other escaped character stand for themselves.
                    result.Append(next);
                    break;
            }
        }

        return result.ToString();
    }

    private static Dictionary<string, string> Read(string resx) =>
        XDocument.Load(resx).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static void Write(string resx, SortedSet<string> keys)
    {
        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(
                "root",
                Header("resmimetype", "text/microsoft-resx"),
                Header("version", "2.0"),
                Header("reader", "System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089"),
                Header("writer", "System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089"),
                keys.Select(k => new XElement(
                    "data",
                    new XAttribute("name", k),
                    new XAttribute(XNamespace.Xml + "space", "preserve"),
                    new XElement("value", k)))));
        Directory.CreateDirectory(Path.GetDirectoryName(resx)!);
        using var writer = new StreamWriter(resx, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        document.Save(writer);
        writer.WriteLine();
    }

    private static XElement Header(string name, string value) => new("resheader", new XAttribute("name", name), new XElement("value", value));

    private static IEnumerable<string> SourceFiles(string folder, params string[] patterns) =>
        patterns.SelectMany(p => Directory.EnumerateFiles(folder, p, SearchOption.AllDirectories))
            .Where(f =>
            {
                var relative = Path.GetRelativePath(folder, f).Replace('\\', '/');
                return !relative.StartsWith("bin/", StringComparison.Ordinal)
                    && !relative.StartsWith("obj/", StringComparison.Ordinal)
                    && !relative.Contains("/bin/", StringComparison.Ordinal)
                    && !relative.Contains("/obj/", StringComparison.Ordinal)
                    && !relative.Contains("Migrations/", StringComparison.Ordinal)
                    && !relative.StartsWith("lib/", StringComparison.Ordinal);
            })
            .Order(StringComparer.Ordinal);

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

    [GeneratedRegex(@"(?<![\w.$])[Ll](?:\[|\.Html\()\s*""(?<text>(?:[^""\\\r\n]|\\.)*)""")]
    private static partial Regex ServerKey();

    [GeneratedRegex(@"(?<![\w.$])[Ll](?:\[|\.Html\()\s*[$@]")]
    private static partial Regex InterpolatedServerKey();

    [GeneratedRegex(@"\[Display\(\s*Name\s*=\s*""(?<text>(?:[^""\\\r\n]|\\.)*)""")]
    private static partial Regex DisplayName();

    [GeneratedRegex(@"\bErrorMessage\s*=\s*""(?<text>(?:[^""\\\r\n]|\\.)*)""")]
    private static partial Regex ErrorMessage();

    [GeneratedRegex(@"(?<![\w$])t\(\s*'(?<text>(?:[^'\\\r\n]|\\.)*)'")]
    private static partial Regex SingleQuotedClientKey();

    [GeneratedRegex(@"(?<![\w$])t\(\s*""(?<text>(?:[^""\\\r\n]|\\.)*)""")]
    private static partial Regex DoubleQuotedClientKey();

    [GeneratedRegex(@"(?<![\w$])t\(\s*`")]
    private static partial Regex TemplateClientKey();
}
