using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Recording;

namespace Nabu.Recorder.Core.Tests;

/// <summary>DSK-01: the preview line for each step, which never shows a masked value.</summary>
public sealed class StepSummaryTests
{
    private static readonly AppInfo Notepad = new() { ProcessName = "notepad", Name = "Notepad", WindowTitle = "Untitled - Notepad" };

    [Fact]
    public void Each_kind_of_step_has_a_line()
    {
        var save = new ControlInfo { Name = "Save", ControlType = "Button" };

        StepSummary.Describe(Event(EventTypes.Click, save)).Should().Be("Click Save (Button) in Notepad");
        StepSummary.Describe(Event(EventTypes.Input, new ControlInfo { Name = "File name:" }) with { Value = "report.txt" })
            .Should().Be("Type \"report.txt\" in File name: in Notepad");
        StepSummary.Describe(Event(EventTypes.Check, new ControlInfo { Name = "Word wrap" }) with { Checked = false }).Should().Be("Clear Word wrap in Notepad");
        StepSummary.Describe(Event(EventTypes.KeyPress) with { Keys = new KeyChord { Key = "S", Ctrl = true, Shift = true } }).Should().Be("Press Ctrl+Shift+S");
        StepSummary.Describe(Event(EventTypes.ExcludedApp) with { App = new AppInfo { ProcessName = "KeePassXC" } }).Should().Be("Used KeePassXC");
        StepSummary.Describe(Event(EventTypes.Click, new ControlInfo { ControlType = "Pane" })).Should().Be("Click a Pane in Notepad");
    }

    [Fact]
    public void A_masked_value_is_never_shown()
    {
        var password = Event(EventTypes.Input, new ControlInfo { Name = "Password", IsPassword = true }) with { Masked = true, Value = "should-not-show" };
        var hidden = Event(EventTypes.Input, new ControlInfo { Name = "Account" }) with { Masked = true, Value = "should-not-show" };

        // PRV-01: a password control's step reads as the extension's does.
        StepSummary.Describe(password).Should().Be("Enter password in Password in Notepad");
        StepSummary.Describe(hidden).Should().Be("Type a hidden value in Account in Notepad");
    }

    private static DesktopEvent Event(string type, ControlInfo? control = null) => new() { Type = type, App = Notepad, Control = control };
}
