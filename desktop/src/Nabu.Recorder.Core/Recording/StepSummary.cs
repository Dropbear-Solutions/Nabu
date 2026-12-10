using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Properties;

namespace Nabu.Recorder.Core.Recording;

/// <summary>
/// DSK-01: a line for each step in the recorder's preview, so the person can see what was recorded and delete a step
/// before it is uploaded. The guide's wording is the server's (StepTextGenerator); this is only a preview. A masked
/// value is never shown. L10N-01: the wording is in Properties/Strings.resx, in the language Windows shows.
/// </summary>
public static class StepSummary
{
    public static string Describe(DesktopEvent step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var app = step.App.Name ?? step.App.ProcessName;
        var target = Target(step);
        return step.Type switch
        {
            EventTypes.Click => Texts.Format(Strings.StepClick, target),
            EventTypes.DoubleClick => Texts.Format(Strings.StepDoubleClick, target),
            EventTypes.Input when step.Control?.IsPassword == true => Texts.Format(Strings.StepPassword, target),
            EventTypes.Input when step.Masked || step.Value is null => Texts.Format(Strings.StepHiddenValue, target),
            EventTypes.Input => Texts.Format(Strings.StepType, step.Value, target),
            EventTypes.Select => Texts.Format(Strings.StepSelect, step.Option ?? step.Value, target),
            EventTypes.Check => Texts.Format(step.Checked == false ? Strings.StepClear : Strings.StepTick, target),
            EventTypes.KeyPress when step.Keys is { } keys => Texts.Format(Strings.StepPress, Chord(keys)),
            EventTypes.KeyPress => Strings.StepPressKey,
            EventTypes.SwitchWindow => Texts.Format(Strings.StepSwitch, app),
            EventTypes.Screenshot => Texts.Format(Strings.StepScreenshot, app),
            EventTypes.ExcludedApp => Texts.Format(Strings.StepUsedApp, app),
            _ => step.Type,
        };
    }

    private static string Target(DesktopEvent step)
    {
        var name = step.Control?.Name;
        var type = step.Control?.ControlType;
        var where = step.App.Name ?? step.App.ProcessName;
        return (name, type) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => Texts.Format(Strings.TargetNameTypeApp, name, type, where),
            ({ Length: > 0 }, _) => Texts.Format(Strings.TargetNameApp, name, where),
            (_, { Length: > 0 }) => Texts.Format(Strings.TargetTypeApp, type, where),
            _ => where,
        };
    }

    private static string Chord(KeyChord keys) =>
        string.Join('+', new[] { keys.Ctrl ? Strings.KeyCtrl : null, keys.Alt ? Strings.KeyAlt : null, keys.Shift ? Strings.KeyShift : null, keys.Meta ? Strings.KeyWin : null, keys.Key }.OfType<string>());
}
