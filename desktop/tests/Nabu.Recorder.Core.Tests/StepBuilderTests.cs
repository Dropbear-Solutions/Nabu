using System.Text.Json;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Core.Settings;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// DSK-01 to DSK-07 (ADR 0068): the events the recorder sends, in the shape the server reads (event format 2 with the
/// desktop fields), and what never leaves the computer whatever happened on it.
/// </summary>
public sealed class StepBuilderTests
{
    private const string Secret = "Desk-Secret-77f1";

    private static readonly DateTimeOffset At = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private static readonly WindowSnapshot Notepad = new(1, 42, "notepad.exe", "Notepad", "Untitled - Notepad", new PixelRect(1920 + 150, 75, 1200, 900), 1.5);
    private static readonly CaptureArea Window = new(CaptureMode.Window, Notepad.Frame, 1.5);
    private static readonly ElementSnapshot Save = new("Save", "Button", "1", "Button", false, new PixelRect(1920 + 150 + 450, 75 + 360, 180, 48));
    private static readonly ElementSnapshot Password = new("Password", "Edit", "PasswordBox", "PasswordBox", true, new PixelRect(1920 + 300, 300, 300, 40));

    private readonly StepBuilder _builder = new(RedactionPolicy.None, ExcludedApps.WithDefaults());

    [Fact]
    public void A_click_names_the_app_and_control_in_physical_pixels_of_its_screenshot()
    {
        var click = _builder.Click(3, At, Notepad, Save, new PixelPoint(1920 + 150 + 500, 75 + 380), Window);

        using var json = JsonDocument.Parse(click.ToJson());
        var root = json.RootElement;
        root.GetProperty("version").GetInt32().Should().Be(2);
        (root.GetProperty("order").GetInt32(), root.GetProperty("type").GetString()).Should().Be((3, "click"));
        root.GetProperty("app").GetProperty("processName").GetString().Should().Be("notepad", "without .exe");
        root.GetProperty("app").GetProperty("windowTitle").GetString().Should().Be("Untitled - Notepad");
        var control = root.GetProperty("control");
        (control.GetProperty("name").GetString(), control.GetProperty("controlType").GetString(), control.GetProperty("automationId").GetString()).Should().Be(("Save", "Button", "1"));
        control.GetProperty("boundingBox").GetRawText().Should().Be("""{"x":450,"y":360,"width":180,"height":48}""");
        root.GetProperty("point").GetRawText().Should().Be("""{"x":500,"y":380}""");
        root.GetProperty("capture").GetRawText().Should().Be("""{"mode":"window","scale":1.5}""");
        root.GetProperty("viewport").GetRawText().Should().Be("""{"width":1200,"height":900}""");
        root.GetProperty("devicePixelRatio").GetDouble().Should().Be(1.5);
        root.TryGetProperty("value", out _).Should().BeFalse("nothing empty is sent");
        DesktopEvent.FromJson(click.ToJson()).Should().BeEquivalentTo(click);
    }

    [Fact]
    public void PRV_01_nothing_typed_into_a_password_control_is_kept_not_even_a_shortcut()
    {
        var input = _builder.Input(4, At, Notepad, Password, Secret, Window);
        var keys = _builder.KeyPress(5, At, Notepad, Password, new KeyChord { Key = "V", Ctrl = true }, Window);

        (input.Value, input.Masked).Should().Be((null, true));
        (keys.Keys, keys.Masked).Should().Be((null, true));
        input.Control!.IsPassword.Should().BeTrue();
        input.Control.Name.Should().Be("Password", "the control's label says where the password goes");
        input.ToJson().Should().NotContain(Secret);
    }

    [Fact]
    public void An_ordinary_value_is_kept_and_capped()
    {
        var name = new ElementSnapshot("File name:", "Edit", "1001", "Edit", false, new PixelRect(2200, 500, 300, 30));

        _builder.Input(6, At, Notepad, name, "report.txt", Window).Value.Should().Be("report.txt");
        _builder.Input(6, At, Notepad, name, new string('x', 3000), Window).Value.Should().HaveLength(StepBuilder.MaxValueLength);
    }

    [Fact]
    public void DSK_07_an_excluded_app_keeps_only_its_names()
    {
        var keePass = new WindowSnapshot(9, 77, @"C:\Program Files\KeePassXC\KeePassXC.exe", "KeePassXC", $"{Secret}.kdbx - KeePassXC", new PixelRect(0, 0, 800, 600), 1);

        _builder.IsExcluded(keePass).Should().BeTrue();
        var used = StepBuilder.ExcludedApp(7, At, keePass);

        used.ToJson().Should().Be("""{"version":2,"order":7,"type":"excludedApp","timestamp":"2026-12-09T10:00:00+00:00","devicePixelRatio":1,"app":{"processName":"KeePassXC","name":"KeePassXC"},"masked":false}""");
    }

    [Fact]
    public void PRV_05_a_window_or_control_named_by_a_rule_keeps_no_title_name_or_value()
    {
        var builder = new StepBuilder(new RedactionPolicy { WindowNames = ["Payroll"], ControlNames = ["SalaryBox"] }, ExcludedApps.WithDefaults());
        var payroll = Notepad with { Title = "Payroll – Ada Lovelace" };
        var salary = new ElementSnapshot("Salary", "Edit", "SalaryBox", "TextBox", false, Save.Bounds);

        var inPayroll = builder.Input(8, At, payroll, Save, "approved", Window);
        var inSalary = builder.Input(9, At, Notepad, salary, "52000", Window);

        inPayroll.App.WindowTitle.Should().BeNull();
        (inPayroll.Control!.Name, inPayroll.Control.AutomationId, inPayroll.Value, inPayroll.Masked).Should().Be((null, null, null, true));
        inPayroll.Control.ControlType.Should().Be("Button");
        (inSalary.Control!.Name, inSalary.Value).Should().Be((null, null));
        inSalary.App.WindowTitle.Should().Be("Untitled - Notepad");
    }

    [Fact]
    public void PRV_04_strict_mode_masks_titles_names_and_values()
    {
        var builder = new StepBuilder(new RedactionPolicy { StrictMode = true }, ExcludedApps.WithDefaults());
        var mail = Notepad with { Title = "ada@example.com - Inbox" };
        var to = new ElementSnapshot("To: ada@example.com", "Edit", "To", "Edit", false, Save.Bounds);

        var step = builder.Input(10, At, mail, to, "card 4111 1111 1111 1111", Window);

        step.App.WindowTitle.Should().Be($"{RedactionPolicy.Mask} - Inbox");
        step.Control!.Name.Should().Be($"To: {RedactionPolicy.Mask}");
        step.Value.Should().Be($"card {RedactionPolicy.Mask}");
    }

    [Fact]
    public void A_point_or_control_outside_the_screenshot_is_left_out()
    {
        var elsewhere = Save with { Bounds = new PixelRect(0, 0, 50, 50) };

        var click = _builder.Click(11, At, Notepad, elsewhere, new PixelPoint(10, 10), Window);

        (click.Point, click.Control!.BoundingBox).Should().Be((null, null));
    }

    [Theory]
    [InlineData("S", true, false, false, null, true)]
    [InlineData("C", true, false, false, "Edit", false)]
    [InlineData("C", true, false, false, "Button", true)]
    [InlineData("S", true, false, false, "Edit", true)]
    [InlineData("F4", false, true, false, "Edit", true)]
    [InlineData("Q", true, true, false, null, false)]
    [InlineData("Enter", false, false, false, "Button", true)]
    [InlineData("Enter", false, false, false, "Edit", false)]
    [InlineData("Tab", false, false, false, "Document", false)]
    [InlineData("A", false, false, false, null, false)]
    [InlineData("F9", true, false, true, null, false)]
    public void DSK_05_shortcuts_become_steps_but_typing_editing_AltGr_and_the_recorders_hotkeys_do_not(string key, bool ctrl, bool alt, bool shift, string? focused, bool kept)
    {
        var chord = new KeyChord { Key = key, Ctrl = ctrl, Alt = alt, Shift = shift };
        var element = focused is null ? null : new ElementSnapshot("Field", focused, null, null, false, default);

        ShortcutFilter.Keep(chord, element, [Hotkey.DefaultStartStop]).Should().Be(kept);
    }
}
