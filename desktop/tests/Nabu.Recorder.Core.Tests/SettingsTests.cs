using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Settings;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// DSK-11 (ADR 0069): the computer's policy wins over the person's policy, which wins over the person's own settings,
/// which win over the defaults. What a policy sets is locked; lists only add; strict mode only turns on.
/// </summary>
public sealed class SettingsTests
{
    [Fact]
    public void With_nothing_set_the_defaults_apply_and_nothing_is_locked()
    {
        var settings = SettingsMerge.Merge(null, null, null);

        settings.ServerUrl.Should().Be(new Uri("https://nabu.here/"));
        (settings.ServerUrlLocked, settings.StrictMode, settings.StrictModeLocked, settings.HotkeysLocked, settings.CaptureModeLocked).Should().Be((false, false, false, false, false));
        settings.CaptureMode.Should().Be(CaptureMode.Window);
        settings.StartStopHotkey.ToString().Should().Be("Ctrl+Shift+F9");
        settings.ExcludedApps.IsExcluded("KeePassXC").Should().BeTrue();
    }

    [Fact]
    public void The_default_server_gives_way_to_the_persons_choice_and_to_a_policys_starting_value()
    {
        var mine = SettingsMerge.Merge(null, null, new SettingValues { ServerUrl = "https://mine.example" });
        var starting = SettingsMerge.Merge(new SettingValues { ServerUrl = "https://nabu.contoso.example", LockServerUrl = false }, null, null);
        var invalid = SettingsMerge.Merge(null, null, new SettingValues { ServerUrl = "http://not-secure.example" });

        (mine.ServerUrl, mine.ServerUrlLocked).Should().Be((new Uri("https://mine.example/"), false));
        (starting.ServerUrl, starting.ServerUrlLocked).Should().Be((new Uri("https://nabu.contoso.example/"), false));
        (invalid.ServerUrl, invalid.ServerUrlLocked).Should().Be((RecorderSettings.DefaultServerUrl, false), "a value that is not valid leaves the default");
    }

    [Fact]
    public void The_computers_policy_sets_and_locks_the_server_over_the_persons_choice()
    {
        var settings = SettingsMerge.Merge(
            new SettingValues { ServerUrl = "https://nabu.contoso.example/" },
            new SettingValues { ServerUrl = "https://other.example" },
            new SettingValues { ServerUrl = "https://mine.example" });

        settings.ServerUrl.Should().Be(new Uri("https://nabu.contoso.example/"));
        settings.ServerUrlLocked.Should().BeTrue();
    }

    [Fact]
    public void The_persons_policy_wins_over_their_own_settings_and_an_invalid_value_is_skipped()
    {
        var settings = SettingsMerge.Merge(
            new SettingValues { ServerUrl = "http://nabu.contoso.example", StartStopHotkey = "F9" },
            new SettingValues { ServerUrl = "https://team.example/nabu" },
            new SettingValues { ServerUrl = "https://mine.example", StartStopHotkey = "Ctrl+Alt+R", CaptureMode = CaptureMode.Monitor });

        settings.ServerUrl.Should().Be(new Uri("https://team.example/nabu/"), "plain HTTP to another computer is never used");
        settings.ServerUrlLocked.Should().BeTrue();
        settings.StartStopHotkey.ToString().Should().Be("Ctrl+Alt+R", "a hotkey without Ctrl, Alt or Windows is skipped");
        settings.HotkeysLocked.Should().BeFalse();
        (settings.CaptureMode, settings.CaptureModeLocked).Should().Be((CaptureMode.Monitor, false));
    }

    [Fact]
    public void Strict_mode_from_a_policy_is_locked_on_and_a_policy_cannot_turn_it_off()
    {
        var forced = SettingsMerge.Merge(new SettingValues { StrictMode = true }, null, new SettingValues { StrictMode = false });
        var notForced = SettingsMerge.Merge(new SettingValues { StrictMode = false }, null, new SettingValues { StrictMode = true });

        (forced.StrictMode, forced.StrictModeLocked).Should().Be((true, true));
        (notForced.StrictMode, notForced.StrictModeLocked).Should().Be((true, false), "false in a policy leaves it to the person");
    }

    [Fact]
    public void Excluded_apps_from_every_place_add_up_and_the_person_can_only_remove_their_own()
    {
        var settings = SettingsMerge.Merge(
            new SettingValues { ExcludedApps = ["Payroll*"] },
            new SettingValues { ExcludedApps = ["HRPortal"] },
            new SettingValues { ExcludedApps = ["Diary.exe", "Diary"] });

        foreach (var app in new[] { "PayrollClient", "HRPortal", "Diary", "KeePass" })
        {
            settings.ExcludedApps.IsExcluded(app).Should().BeTrue(app);
        }

        settings.UserExcludedApps.Should().Equal("Diary");
    }

    [Theory]
    [InlineData("Ctrl+Shift+F9", "Ctrl+Shift+F9")]
    [InlineData(" control + alt + r ", "Ctrl+Alt+R")]
    [InlineData("Win+Shift+PrintScreen", "Shift+Win+PrintScreen")]
    [InlineData("Alt+f12", "Alt+F12")]
    public void Hotkeys_are_read_as_Windows_writes_them(string text, string expected)
    {
        Hotkey.TryParse(text, out var hotkey).Should().BeTrue();
        hotkey!.ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData("Shift+A")]
    [InlineData("A")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+F25")]
    [InlineData("Ctrl+é")]
    [InlineData("")]
    public void Hotkeys_someone_could_type_as_text_are_refused(string text)
    {
        Hotkey.TryParse(text, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("https://nabu.example.com", "https://nabu.example.com/")]
    [InlineData("https://nabu.example.com/sub/", "https://nabu.example.com/sub/")]
    [InlineData("http://127.0.0.1:5000", "http://127.0.0.1:5000/")]
    [InlineData("http://nabu.example.com", null)]
    [InlineData("https://nabu.example.com/?x=1", null)]
    [InlineData("https://user:pass@nabu.example.com", null)]
    [InlineData("nabu.example.com", null)]
    public void Only_secure_server_addresses_are_used(string text, string? expected)
    {
        SettingsMerge.ServerUri(text)?.AbsoluteUri.Should().Be(expected);
        if (expected is null)
        {
            SettingsMerge.ServerUri(text).Should().BeNull();
        }
    }

    [Fact]
    public void A_policy_can_suggest_a_server_without_locking_it()
    {
        var policy = new SettingValues { ServerUrl = "https://suggested.example.com", LockServerUrl = false };

        var chosen = SettingsMerge.Merge(policy, null, new SettingValues { ServerUrl = "https://mine.example.com" });
        var suggested = SettingsMerge.Merge(policy, null, null);

        (chosen.ServerUrl!.Host, chosen.ServerUrlLocked).Should().Be(("mine.example.com", false));
        (suggested.ServerUrl!.Host, suggested.ServerUrlLocked).Should().Be(("suggested.example.com", false));
        SettingsMerge.Merge(policy with { LockServerUrl = true }, null, new SettingValues { ServerUrl = "https://mine.example.com" })
            .ServerUrlLocked.Should().BeTrue();
    }

    [Fact]
    public void The_persons_settings_are_saved_and_read_back_and_a_damaged_file_counts_as_none()
    {
        var root = Path.Combine(Path.GetTempPath(), "nabu-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new UserSettingsStore(root);
            store.Load().Should().BeEquivalentTo(new SettingValues());

            store.Save(new SettingValues { ServerUrl = "https://nabu.example.com", CaptureMode = CaptureMode.Region, ExcludedApps = ["Payroll"], LockServerUrl = false });
            var read = store.Load();

            (read.ServerUrl, read.CaptureMode, read.LockServerUrl).Should().Be(("https://nabu.example.com", CaptureMode.Region, (bool?)null));
            read.ExcludedApps.Should().Equal("Payroll");
            File.ReadAllText(store.Path).Should().Contain("\"Region\"", "the capture mode is written by name");

            File.WriteAllText(store.Path, "{ not json");
            store.Load().Should().BeEquivalentTo(new SettingValues());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void DSK_03_the_region_chosen_last_time_is_kept_beside_the_settings_and_never_in_them()
    {
        var root = Path.Combine(Path.GetTempPath(), "nabu-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new UserSettingsStore(root);
            store.LoadLastRegion().Should().BeNull();

            store.SaveLastRegion(new PixelRect(-1920, 40, 800, 600));

            store.LoadLastRegion().Should().Be(new PixelRect(-1920, 40, 800, 600));
            File.Exists(store.Path).Should().BeFalse("the person's settings are not touched");
            File.WriteAllText(Path.Combine(root, "last-region.txt"), "not a region");
            store.LoadLastRegion().Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(0x41, "A")]
    [InlineData(0x39, "9")]
    [InlineData(0x70, "F1")]
    [InlineData(0x87, "F24")]
    [InlineData(0x0D, "Enter")]
    [InlineData(0x2C, "PrintScreen")]
    public void Virtual_keys_have_the_names_hotkeys_use(int code, string name)
    {
        VirtualKeys.Name(code).Should().Be(name);
        VirtualKeys.Code(name).Should().Be(code);
        Hotkey.TryParse("Ctrl+" + name, out var hotkey).Should().BeTrue();
        VirtualKeys.Code(hotkey!.Key).Should().Be(code);
    }

    [Theory]
    [InlineData(0xBA)]
    [InlineData(0x60)]
    [InlineData(0xA0)]
    public void Keys_without_a_name_are_never_reported(int code) => VirtualKeys.Name(code).Should().BeNull();
}
