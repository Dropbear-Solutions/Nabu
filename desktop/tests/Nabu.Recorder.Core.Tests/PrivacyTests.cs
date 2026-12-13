using System.Text.RegularExpressions;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Upload;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// DSK-07, PRV-04, PRV-05 (ADR 0047, ADR 0068): excluded apps, window and control name rules, strict mode with the
/// server's own detectors, and which parts of a screenshot are blurred.
/// </summary>
public sealed partial class PrivacyTests
{
    private static readonly CaptureArea Area = new(CaptureMode.Monitor, new PixelRect(-1920, 0, 1920, 1080), 1.5);

    [Theory]
    [InlineData("KeePassXC")]
    [InlineData("keepassxc.exe")]
    [InlineData(@"C:\Program Files\KeePassXC\KeePassXC.exe")]
    [InlineData("1Password.EXE")]
    [InlineData("Bitwarden")]
    [InlineData("CredentialUIBroker.exe")]
    [InlineData("RoboForm")]
    public void Password_managers_and_the_credential_prompt_are_excluded_by_default(string process)
    {
        ExcludedApps.WithDefaults().IsExcluded(process).Should().BeTrue();
    }

    [Theory]
    [InlineData("notepad")]
    [InlineData("KeePassXC-helper")]
    [InlineData("")]
    [InlineData(null)]
    public void Other_programs_are_not(string? process)
    {
        ExcludedApps.WithDefaults().IsExcluded(process).Should().BeFalse();
    }

    [Fact]
    public void Organisations_and_people_add_entries_with_a_trailing_wildcard_and_bad_entries_are_ignored()
    {
        var apps = ExcludedApps.WithDefaults(["Payroll*", " HRPortal.exe ", "bad|name", "*", new string('a', 300), ""]);

        apps.IsExcluded("PayrollClient").Should().BeTrue();
        apps.IsExcluded("hrportal").Should().BeTrue();
        apps.IsExcluded("anything").Should().BeFalse("a bare * is not an entry");
        apps.Entries.Should().Contain(["HRPortal", "Payroll*"]).And.NotContain(e => e.Contains('|'));
    }

    [Fact]
    public void Window_rules_match_a_part_of_the_title_and_control_rules_the_whole_name_or_id_ignoring_case()
    {
        var policy = new RedactionPolicy { WindowNames = ["payroll"], ControlNames = ["SalaryBox", "Salary"] };

        policy.IsWindowHidden("Payroll – Employees").Should().BeTrue();
        policy.IsWindowHidden("Expenses").Should().BeFalse();
        policy.IsControlHidden("Basic salary", "salarybox").Should().BeTrue();
        policy.IsControlHidden("SALARY", null).Should().BeTrue();
        policy.IsControlHidden("Salary history", "History").Should().BeFalse();
    }

    [Fact]
    public void Strict_mode_masks_what_the_servers_detectors_find_and_nothing_without_it()
    {
        var strict = new RedactionPolicy { StrictMode = true };

        strict.MaskText("Mail ada@example.com about card 4111 1111 1111 1111").Should().Be($"Mail {RedactionPolicy.Mask} about card {RedactionPolicy.Mask}");
        RedactionPolicy.None.MaskText("ada@example.com").Should().Be("ada@example.com");
    }

    [Fact]
    public void The_linked_detectors_use_the_servers_rule_length()
    {
        var server = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Nabu.Core", "Privacy", "RedactionSettings.cs"));

        ValueMaxLength().Match(server).Groups[1].Value.Should().Be(Nabu.Core.Privacy.RedactionRule.ValueMaxLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Controls_named_by_a_rule_and_in_strict_mode_passwords_and_sensitive_text_are_blurred_with_a_margin()
    {
        var policy = new RedactionPolicy { StrictMode = true, ControlNames = ["SalaryBox"] };
        var texts = new[]
        {
            new ScreenText(new PixelRect(-1900, 100, 200, 30), ScreenTextKind.Control, "Salary", AutomationId: "SalaryBox"),
            new ScreenText(new PixelRect(-1900, 200, 200, 30), ScreenTextKind.Control, "Password", IsPassword: true),
            new ScreenText(new PixelRect(-1900, 300, 200, 30), ScreenTextKind.Control, "Email", Value: "ada@example.com"),
            new ScreenText(new PixelRect(-1900, 400, 200, 30), ScreenTextKind.Control, "Amount", Value: "42.50"),
        };

        var regions = RedactionPlanner.BlurRegions(Area, texts, policy);

        // 3 logical pixels of margin at 150 % is 5 physical pixels (4.5, rounded away from zero).
        regions.Should().Equal(new PixelRect(15, 95, 210, 40), new PixelRect(15, 195, 210, 40), new PixelRect(15, 295, 210, 40));
    }

    [Fact]
    public void Without_strict_mode_only_rules_blur_and_a_hidden_window_is_blurred_whole()
    {
        var policy = new RedactionPolicy { WindowNames = ["Payroll"] };
        var texts = new[]
        {
            new ScreenText(new PixelRect(-1900, 300, 200, 30), ScreenTextKind.Control, "Email", Value: "ada@example.com"),
            new ScreenText(new PixelRect(-1500, 100, 800, 600), ScreenTextKind.Window, "Payroll – Employees"),
        };

        RedactionPlanner.BlurRegions(Area, texts, policy).Should().Equal(new PixelRect(415, 95, 810, 610));
    }

    [Fact]
    public void In_strict_mode_a_screen_that_could_not_be_read_through_is_blurred_whole()
    {
        var strict = new RedactionPolicy { StrictMode = true };

        RedactionPlanner.BlurRegions(Area, [], strict, complete: false).Should().Equal(new PixelRect(0, 0, 1920, 1080));
        RedactionPlanner.BlurRegions(Area, [], RedactionPolicy.None, complete: false).Should().BeEmpty("without strict mode, what was read is enough");
    }

    [Fact]
    public void A_workspace_whose_policy_was_never_read_is_recorded_in_strict_mode()
    {
        PolicyCache.ToRedaction(null, strictFromSettings: false).StrictMode.Should().BeTrue();

        var relaxed = PolicyCache.ToRedaction(new RecordingPolicyDto { StrictMode = false, ControlNames = ["SalaryBox"] }, strictFromSettings: false);
        relaxed.StrictMode.Should().BeFalse();
        relaxed.ControlNames.Should().Equal("SalaryBox");
        PolicyCache.ToRedaction(new RecordingPolicyDto { StrictMode = false }, strictFromSettings: true).StrictMode.Should().BeTrue("the organisation or the person adds strict mode");
    }

    [Fact]
    public async Task The_policy_last_seen_is_used_when_the_server_cannot_be_reached()
    {
        var root = Directory.CreateTempSubdirectory("nabu-policy-").FullName;
        try
        {
            var cache = new PolicyCache(root);
            var server = new Uri("https://nabu.example.com/");
            var online = await cache.ResolveAsync(server, null, _ => Task.FromResult(new RecordingPolicyDto { WindowNames = ["Payroll"] }), false, TestContext.Current.CancellationToken);
            var offline = await cache.ResolveAsync(server, null, _ => throw new RecordingApiException("offline", statusCode: null), false, TestContext.Current.CancellationToken);
            var otherWorkspace = await cache.ResolveAsync(server, Guid.NewGuid(), _ => throw new RecordingApiException("offline", statusCode: null), false, TestContext.Current.CancellationToken);

            (online.FromServer, offline.FromServer).Should().Be((true, false));
            offline.Policy.WindowNames.Should().Equal("Payroll");
            offline.Policy.StrictMode.Should().BeFalse();
            otherWorkspace.Policy.StrictMode.Should().BeTrue("that workspace's policy was never read");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Nabu.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }

    [GeneratedRegex(@"ValueMaxLength\s*=\s*(\d+)")]
    private static partial Regex ValueMaxLength();
}
