using System.Text.Json;
using Nabu.Core.Generation;
using Nabu.Core.Guides;

namespace Nabu.UnitTests.Generation;

/// <summary>
/// DSK-01 to DSK-07 and GEN-01 to GEN-06 (ADR 0068): a desktop recording becomes a guide with the same rules as the
/// extension's: steps name the control and the app, window switches and excluded apps have steps of their own, highlights
/// come from physical pixels of the screenshot (DSK-04), and sections follow the apps.
/// </summary>
public sealed class DesktopPlannerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime RecordedUtc = new(2026, 12, 9, 9, 5, 0, DateTimeKind.Utc);
    private static readonly DesktopApp Notepad = new() { ProcessName = "notepad", Name = "Notepad", WindowTitle = "Untitled - Notepad" };
    private static readonly DesktopApp Settings = new() { ProcessName = "SystemSettings", Name = "Settings", WindowTitle = "Settings" };
    private static readonly DesktopApp TestApp = new() { ProcessName = "Nabu.Recorder.TestApp", Name = "Nabu test app", WindowTitle = "Nabu test app" };
    private static readonly DesktopApp KeePass = new() { ProcessName = "KeePassXC", Name = "KeePassXC" };

    private readonly GuidePlanner _planner = new(new TemplateStepTextGenerator());
    private int _order;

    [Fact]
    public void Desktop_steps_name_the_control_and_the_app()
    {
        var plan = Plan(
            Click(0, Notepad, Control("File", "MenuItem", "File")),
            Click(2, Notepad, Control("Save as", "MenuItem", "SaveAs")),
            Click(4, Notepad, Control("File name:", "Edit", "1001")),
            Input(6, Notepad, Control("File name:", "Edit", "1001"), "report.txt"),
            Click(8, Notepad, Control("Save", "Button", "1")),
            DoubleClick(12, TestApp, Control("Quarterly report", "ListItem", "Report1")),
            Click(16, TestApp, Control(null, "Pane", null)));

        plan.Steps.Select(s => s.Text.Text).Should().Equal(
            "Click the File menu item in Notepad",
            "Click the Save as menu item in Notepad",
            "Type \"report.txt\" into File name:",
            "Click the Save button in Notepad",
            "Double-click Quarterly report in Nabu test app",
            "Click in Nabu test app");
        plan.Steps.Select(s => s.Text.Html).Should().Contain("<p>Click the <strong>Save</strong> button in <strong>Notepad</strong></p>");
        plan.Steps[^1].Text.NeedsReview.Should().BeTrue("a control with no name says too little");
        plan.Steps[2].TypedValue.Should().Be("report.txt");
        plan.Steps.Should().AllSatisfy(s => s.PageUrl.Should().BeNull());
        plan.Steps[0].PageTitle.Should().Be("Untitled - Notepad");
        plan.SourceDomain.Should().BeNull("a desktop recording has no site");
    }

    [Fact]
    public void PRV_01_a_password_control_becomes_a_password_step_without_its_value()
    {
        var password = Control("Password", "Edit", "PasswordBox") with { IsPassword = true };
        var plan = Plan(Click(0, TestApp, password), Input(1, TestApp, password, null, masked: true));

        var step = plan.Steps.Should().ContainSingle().Subject;
        step.Text.Text.Should().Be("Enter your password in Password");
        step.TypedValue.Should().BeNull();
    }

    [Fact]
    public void Choices_and_check_boxes_in_desktop_apps_use_the_usual_sentences()
    {
        var plan = Plan(
            Click(0, TestApp, Control("Colour", "ComboBox", "ColourCombo")),
            Select(1, TestApp, Control("Colour", "ComboBox", "ColourCombo"), "Green"),
            Click(4, TestApp, Control("Remember me", "CheckBox", "RememberCheck")),
            Check(4.1, TestApp, Control("Remember me", "CheckBox", "RememberCheck"), true));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Select Green from Colour", "Check Remember me");
    }

    [Fact]
    public void DSK_07_an_excluded_app_is_one_used_step_without_a_screenshot_flagged_for_review()
    {
        var plan = Plan(
            Click(0, Notepad, Control("Save", "Button", "1"), Image("save")),
            SwitchWindow(3, KeePass, Image("leaked")),
            Excluded(4, KeePass),
            Excluded(9, KeePass),
            Click(20, Notepad, Control("Save", "Button", "1"), Image("again")));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Click the Save button in Notepad", "Used KeePassXC", "Click the Save button in Notepad");
        var used = plan.Steps[1];
        (used.ActionType, used.Image, used.Highlight, used.Text.NeedsReview).Should().Be((StepActionType.UsedApp, null, null, true));
        used.Text.Html.Should().Be("<p>Used <strong>KeePassXC</strong></p>");
        used.TargetJson.Should().NotContain("windowTitle");
    }

    [Fact]
    public void Window_switches_say_where_the_person_went_and_only_where_they_stopped_counts()
    {
        var plan = Plan(
            Click(0, Notepad, Control("Save", "Button", "1")),
            SwitchWindow(2, TestApp),
            SwitchWindow(3, Settings, Image("settings")),
            Click(5, Settings, Control("System", "ListItem", "SystemSettings_System")),
            SwitchWindow(8, Notepad),
            SwitchWindow(9, Settings));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Click the Save button in Notepad", "Switch to Settings", "Click System in Settings");
        plan.Steps[1].ActionType.Should().Be(StepActionType.SwitchTab);
        plan.Steps[1].Highlight.Should().BeNull("a window switch points at no control");
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void DSK_04_the_highlight_frames_the_control_in_physical_pixels_of_the_screenshot(double scale)
    {
        // A 100 x 30 button at (200, 100) in logical pixels of a window captured at this scale.
        var box = new CssRect(200 * scale, 100 * scale, 100 * scale, 30 * scale);
        var image = new EventImage("shot", (int)(1280 * scale), (int)(720 * scale));
        var plan = Plan(Click(0, Notepad, Control("Save", "Button", "1") with { BoundingBox = box }, image, scale));

        var highlight = plan.Steps.Should().ContainSingle().Subject.Highlight!;
        highlight.X.Should().BeCloseTo((int)(200 * scale), 4);
        highlight.Y.Should().BeCloseTo((int)(100 * scale), 4);
        highlight.Width.Should().BeCloseTo((int)(100 * scale), 4);
        highlight.Height.Should().BeCloseTo((int)(30 * scale), 4);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void DSK_04_without_a_control_to_frame_the_highlight_is_centred_on_the_click(double scale)
    {
        var image = new EventImage("shot", (int)(1280 * scale), (int)(720 * scale));
        var whole = new CssRect(0, 0, 1280 * scale, 700 * scale);
        var source = Click(0, Notepad, Control("Text editor", "Document", "15") with { BoundingBox = whole }, image, scale);
        var plan = Plan(source with { Event = source.Event with { Point = new ClickPoint(640 * scale, 360 * scale) } });

        var highlight = plan.Steps.Single().Highlight!;
        var side = GuidePlanner.PointHighlightSize * scale;
        (highlight.X + (highlight.Width / 2.0)).Should().BeApproximately(640 * scale, 4);
        (highlight.Y + (highlight.Height / 2.0)).Should().BeApproximately(360 * scale, 4);
        highlight.Width.Should().BeCloseTo((int)side, 4);
    }

    [Fact]
    public void DSK_04_a_screenshot_the_server_resized_keeps_its_highlight_in_place()
    {
        var uploaded = new CssSize(10000, 5000);
        var stored = new EventImage("shot", 8192, 4096);
        var e = Event(RecordedEventType.Click, 0, Notepad) with
        {
            Control = Control("Save", "Button", "1") with { BoundingBox = new CssRect(5000, 2500, 200, 100) },
            Viewport = uploaded,
        };

        var highlight = GuidePlanner.DesktopHighlight(e, stored)!;

        highlight.Should().Be(new ImageRect(4096, 2048, 164, 82));
    }

    [Fact]
    public void Sections_follow_the_apps_and_are_named_after_them()
    {
        var plan = Plan(
            Click(0, Notepad, Control("File", "MenuItem", "File")),
            Click(2, Notepad, Control("Save", "MenuItem", "Save")),
            SwitchWindow(4, Settings),
            Click(6, Settings, Control("System", "ListItem", "System")),
            Click(8, Settings, Control("Display", "ListItem", "Display")),
            Click(10, TestApp with { WindowTitle = "Other window" }, Control("OK", "Button", "OkButton")),
            Click(12, TestApp, Control("Cancel", "Button", "CancelButton")));

        plan.Sections.Should().Equal(new PlannedSection(0, "Notepad"), new PlannedSection(2, "Settings"), new PlannedSection(5, "Nabu test app"));
    }

    [Fact]
    public void The_title_names_the_app_and_the_target_json_holds_the_control_but_not_the_window_title()
    {
        var plan = Plan(Click(0, TestApp, Control("Submit expense", "Button", "SubmitButton"), Image("submit")));

        plan.Title.Should().Be("How to submit expense in Nabu test app");
        var target = JsonDocument.Parse(plan.Steps[0].TargetJson!).RootElement;
        target.GetProperty("app").GetProperty("processName").GetString().Should().Be("Nabu.Recorder.TestApp");
        target.GetProperty("control").GetProperty("automationId").GetString().Should().Be("SubmitButton");
        target.GetProperty("control").GetProperty("controlType").GetString().Should().Be("Button");
        target.GetProperty("capture").GetProperty("scale").GetDouble().Should().Be(1);
        plan.Steps[0].TargetJson.Should().NotContain("windowTitle", "the title is the step's page title, which is masked");
    }

    private GuidePlan Plan(params PlannerEvent[] events) => _planner.Plan(events, RecordedUtc);

    private static DesktopControl Control(string? name, string type, string? automationId) => new()
    {
        Name = name,
        ControlType = type,
        AutomationId = automationId,
        BoundingBox = new CssRect(10, 10, 80, 30),
    };

    private static EventImage Image(string key) => new(key, 1280, 720);

    private RecordedEvent Event(RecordedEventType type, double seconds, DesktopApp app, double scale = 1) => new()
    {
        Version = RecordedEvent.Version2,
        Order = ++_order,
        Sequence = _order,
        Type = type,
        Timestamp = Start.AddSeconds(seconds),
        Title = app.WindowTitle,
        App = app,
        Platform = "windows",
        Capture = new DesktopCapture { Mode = "window", Scale = scale },
    };

    private PlannerEvent Click(double seconds, DesktopApp app, DesktopControl control, EventImage? image = null, double scale = 1) =>
        new(Event(RecordedEventType.Click, seconds, app, scale) with { Control = control }, image ?? Image("click" + _order));

    private PlannerEvent DoubleClick(double seconds, DesktopApp app, DesktopControl control) =>
        new(Event(RecordedEventType.DoubleClick, seconds, app) with { Control = control }, null);

    private PlannerEvent Input(double seconds, DesktopApp app, DesktopControl control, string? value, bool masked = false) =>
        new(Event(RecordedEventType.Input, seconds, app) with { Control = control, Value = value, Masked = masked }, null);

    private PlannerEvent Select(double seconds, DesktopApp app, DesktopControl control, string option) =>
        new(Event(RecordedEventType.Select, seconds, app) with { Control = control, Option = option }, null);

    private PlannerEvent Check(double seconds, DesktopApp app, DesktopControl control, bool isChecked) =>
        new(Event(RecordedEventType.Check, seconds, app) with { Control = control, Checked = isChecked }, null);

    private PlannerEvent SwitchWindow(double seconds, DesktopApp app, EventImage? image = null) =>
        new(Event(RecordedEventType.SwitchWindow, seconds, app), image);

    private PlannerEvent Excluded(double seconds, DesktopApp app) =>
        new(Event(RecordedEventType.ExcludedApp, seconds, app) with { Capture = null, Title = null }, null);
}
