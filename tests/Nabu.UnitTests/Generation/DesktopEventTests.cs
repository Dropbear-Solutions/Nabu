using Nabu.Core.Generation;

namespace Nabu.UnitTests.Generation;

/// <summary>
/// DSK-01 to DSK-07 (ADR 0068): the desktop fields of event format version 2. What the Windows desktop recorder sends is
/// checked and capped like the extension's events; PRV-01 holds whatever the client sends, and an excluded app keeps
/// only its names.
/// </summary>
public sealed class DesktopEventTests
{
    private const string Secret = "Desk-Sentinel-41c7";

    [Fact]
    public void A_desktop_click_keeps_its_app_control_capture_and_point_and_has_no_page()
    {
        var json = """
            {"version":2,"order":4,"type":"click","timestamp":"2026-12-09T10:00:00Z","url":"https://ignored.example.com",
             "title":"ignored","viewport":{"width":2880,"height":1620},"devicePixelRatio":1.5,
             "app":{"processName":" Notepad.EXE ","name":"Notepad","windowTitle":" Untitled - Notepad "},
             "control":{"name":" Save ","controlType":"Button","automationId":"1","className":"Button","boundingBox":{"x":300,"y":240,"width":120,"height":45}},
             "capture":{"mode":" Window ","scale":1.5},"point":{"x":350.5,"y":260},
             "target":{"tag":"button","label":"page element"}}
            """;

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        parsed!.IsDesktop.Should().BeTrue();
        parsed.App.Should().BeEquivalentTo(new DesktopApp { ProcessName = "Notepad", Name = "Notepad", WindowTitle = "Untitled - Notepad" });
        parsed.Control!.Name.Should().Be("Save");
        parsed.Control.ControlType.Should().Be("Button");
        parsed.Control.BoundingBox.Should().Be(new CssRect(300, 240, 120, 45));
        parsed.Capture.Should().BeEquivalentTo(new DesktopCapture { Mode = "window", Scale = 1.5 });
        parsed.Point.Should().Be(new ClickPoint(350.5, 260));
        (parsed.Url, parsed.Title, parsed.Target, parsed.Platform).Should().Be((null, "Untitled - Notepad", null, "windows"));
        RecordedEvent.FromStoredJson(parsed.ToJson()).Should().BeEquivalentTo(parsed);
    }

    [Theory]
    [InlineData("input", ""","value":"%S" """)]
    [InlineData("keyPress", ""","keys":{"key":"v","ctrl":true}""")]
    public void PRV_01_nothing_typed_into_a_password_control_is_kept_whatever_the_client_sends(string type, string extra)
    {
        var json = $$"""
            {"version":2,"order":1,"type":"{{type}}","app":{"processName":"TestApp","name":"Test app","windowTitle":"Sign in"},
             "control":{"name":"Password","controlType":"Edit","automationId":"PasswordBox","isPassword":true}{{extra.Replace("%S", Secret, StringComparison.Ordinal)}}}
            """;

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        (parsed!.Value, parsed.Keys, parsed.Masked).Should().Be((null, null, true));
        parsed.IsSensitiveField.Should().BeTrue();
        parsed.Control!.Name.Should().Be("Password", "the control's label is kept, never what was typed into it");
        parsed.ToJson().Should().NotContain(Secret);
    }

    [Fact]
    public void A_typed_value_of_an_ordinary_edit_control_is_kept()
    {
        var json = """
            {"version":2,"order":2,"type":"input","app":{"processName":"notepad","name":"Notepad","windowTitle":"Save as"},
             "control":{"name":"File name:","controlType":"Edit","automationId":"1001"},"value":"report.txt"}
            """;

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        (parsed!.Value, parsed.Masked).Should().Be(("report.txt", false));
    }

    [Fact]
    public void DSK_07_an_excluded_app_keeps_only_its_names()
    {
        var json = $$$"""
            {"version":2,"order":3,"type":"excludedApp","viewport":{"width":1920,"height":1080},
             "app":{"processName":"KeePassXC.exe","name":"KeePassXC","windowTitle":"Passwords-{{{Secret}}}.kdbx - KeePassXC"},
             "control":{"name":"{{{Secret}}}","controlType":"Edit"},"capture":{"mode":"monitor","scale":1},"point":{"x":5,"y":5},
             "value":"{{{Secret}}}","keys":{"key":"c","ctrl":true}}
            """;

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        parsed!.Type.Should().Be(RecordedEventType.ExcludedApp);
        parsed.App.Should().BeEquivalentTo(new DesktopApp { ProcessName = "KeePassXC", Name = "KeePassXC" });
        (parsed.Title, parsed.Control, parsed.Capture, parsed.Point, parsed.Viewport, parsed.Value, parsed.Keys)
            .Should().Be((null, null, null, null, null, null, null));
        parsed.ToJson().Should().NotContain(Secret);
    }

    [Fact]
    public void A_window_switch_is_about_its_app_and_window_and_keeps_no_control()
    {
        var json = """
            {"version":2,"order":5,"type":"switchWindow","app":{"processName":"SystemSettings","name":"Settings","windowTitle":"Settings"},
             "control":{"name":"System","controlType":"ListItem"},"point":{"x":10,"y":10}}
            """;

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        (parsed!.Type, parsed.Title, parsed.Control, parsed.Point).Should().Be((RecordedEventType.SwitchWindow, "Settings", null, null));
    }

    [Theory]
    [InlineData("""{"version":2,"order":1,"type":"click","control":{"name":"Save"}}""")]
    [InlineData("""{"version":2,"order":1,"type":"click","app":{"windowTitle":"Only a title"}}""")]
    [InlineData("""{"version":2,"order":1,"type":"navigate","app":{"name":"Notepad"}}""")]
    [InlineData("""{"version":2,"order":1,"type":"switchTab","app":{"name":"Notepad"}}""")]
    [InlineData("""{"version":2,"order":1,"type":"click","app":{"name":"Notepad"},"capture":{"mode":"desktop"}}""")]
    [InlineData("""{"version":2,"order":1,"type":"click","app":{"name":"Notepad"},"capture":{"mode":"window","scale":0}}""")]
    [InlineData("""{"version":2,"order":1,"type":"click","app":{"name":"Notepad"},"capture":{"mode":"window","scale":11}}""")]
    [InlineData("""{"version":2,"order":1,"type":"click","app":{"name":"Notepad"},"control":{"boundingBox":{"x":0,"y":0,"width":-1,"height":4}}}""")]
    [InlineData("""{"version":2,"order":1,"type":"click","app":{"name":"Notepad"},"point":{"x":2000000,"y":0}}""")]
    [InlineData("""{"version":2,"order":1,"type":"excludedApp"}""")]
    public void Malformed_desktop_events_are_refused_with_a_reason(string json)
    {
        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeFalse();
        parsed.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("""{"version":1,"sequence":1,"type":"click","app":{"name":"Notepad"}}""")]
    [InlineData("""{"version":1,"sequence":1,"type":"excludedApp","app":{"name":"KeePassXC"}}""")]
    [InlineData("""{"version":1,"sequence":1,"type":"switchWindow","app":{"name":"Settings"}}""")]
    public void Desktop_events_are_refused_in_version_1(string json)
    {
        RecordedEvent.TryParse(json, out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Long_desktop_strings_are_capped()
    {
        var json = $$$"""
            {"version":2,"order":1,"type":"click","app":{"processName":"{{{new string('p', 300)}}}","name":"{{{new string('n', 300)}}}","windowTitle":"{{{new string('w', 900)}}}"},
             "control":{"name":"{{{new string('c', 300)}}}","controlType":"{{{new string('t', 90)}}}","automationId":"{{{new string('a', 300)}}}","className":"{{{new string('k', 300)}}}"}}
            """;

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        parsed!.App!.ProcessName.Should().HaveLength(DesktopApp.MaxProcessNameLength);
        parsed.App.Name.Should().HaveLength(RecordedEvent.MaxLabelLength);
        parsed.App.WindowTitle.Should().HaveLength(DesktopApp.MaxWindowTitleLength);
        parsed.Control!.Name.Should().HaveLength(RecordedEvent.MaxLabelLength);
        parsed.Control.ControlType.Should().HaveLength(DesktopControl.MaxTypeLength);
        parsed.Control.AutomationId.Should().HaveLength(RecordedEvent.MaxLabelLength);
        parsed.Control.ClassName.Should().HaveLength(RecordedEvent.MaxLabelLength);
    }
}
