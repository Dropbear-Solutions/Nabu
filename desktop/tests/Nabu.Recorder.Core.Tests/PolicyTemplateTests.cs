using System.Text.RegularExpressions;
using System.Xml.Linq;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Settings;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// DSK-11 (ADR 0069): the ADMX template writes exactly the registry values the recorder reads (the names of
/// <see cref="SettingValues"/>), and its English ADML has every text and presentation it refers to.
/// </summary>
public sealed partial class PolicyTemplateTests
{
    private static readonly XNamespace Policy = "http://schemas.microsoft.com/GroupPolicy/2006/07/PolicyDefinitions";

    [Fact]
    public void The_template_writes_the_values_the_recorder_reads()
    {
        var admx = XDocument.Load(Path.Combine(PolicyFolder(), "Nabu.Recorder.admx"));
        var settings = typeof(SettingValues).GetProperties().Select(p => p.Name).ToHashSet();

        var keys = admx.Descendants().Attributes("key").Select(a => a.Value).Distinct().ToList();
        var valueNames = admx.Descendants().Attributes("valueName").Select(a => a.Value).ToList();
        var lists = admx.Descendants(Policy + "list").Select(l => l.Attribute("key")!.Value.Split('\\')[^1]).ToList();

        keys.Should().BeEquivalentTo([@"Software\Policies\Nabu\Recorder", @"Software\Policies\Nabu\Recorder\ExcludedApps"]);
        valueNames.Concat(lists).Should().OnlyContain(name => settings.Contains(name));
        valueNames.Concat(lists).Should().BeEquivalentTo(settings, "every setting can be set by policy");
        admx.Descendants(Policy + "enum").Single().Descendants(Policy + "string").Select(s => Enum.Parse<CaptureMode>(s.Value))
            .Should().BeEquivalentTo(Enum.GetValues<CaptureMode>());
    }

    [Fact]
    public void The_english_texts_have_everything_the_template_refers_to()
    {
        var admx = File.ReadAllText(Path.Combine(PolicyFolder(), "Nabu.Recorder.admx"));
        var adml = XDocument.Load(Path.Combine(PolicyFolder(), "en-US", "Nabu.Recorder.adml"));
        var strings = adml.Descendants(Policy + "string").Select(s => s.Attribute("id")!.Value).ToHashSet();
        var presentations = adml.Descendants(Policy + "presentation").Select(p => p.Attribute("id")!.Value).ToHashSet();
        var elements = XDocument.Parse(admx).Descendants(Policy + "elements").Elements().Select(e => e.Attribute("id")!.Value).ToHashSet();
        var refIds = adml.Descendants().Attributes("refId").Select(a => a.Value).ToHashSet();

        Reference().Matches(admx).Where(m => m.Groups[1].Value == "string").Select(m => m.Groups[2].Value).Should().OnlyContain(id => strings.Contains(id));
        Reference().Matches(admx).Where(m => m.Groups[1].Value == "presentation").Select(m => m.Groups[2].Value).Should().OnlyContain(id => presentations.Contains(id));
        refIds.Should().BeEquivalentTo(elements, "every element of a policy has a control in its presentation");
    }

    [Fact]
    public void The_hotkey_defaults_in_the_texts_are_the_recorders()
    {
        var adml = File.ReadAllText(Path.Combine(PolicyFolder(), "en-US", "Nabu.Recorder.adml"));

        adml.Should().Contain($"<defaultValue>{Hotkey.DefaultStartStop}</defaultValue>")
            .And.Contain($"<defaultValue>{Hotkey.DefaultPause}</defaultValue>")
            .And.Contain($"<defaultValue>{Hotkey.DefaultScreenshot}</defaultValue>");
    }

    private static string PolicyFolder() => Path.Combine(PrivacyTests.RepositoryRoot(), "desktop", "policy");

    [GeneratedRegex(@"\$\((string|presentation)\.([A-Za-z0-9_]+)\)")]
    private static partial Regex Reference();
}
