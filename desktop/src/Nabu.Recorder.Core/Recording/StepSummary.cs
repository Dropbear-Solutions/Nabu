using Nabu.Recorder.Core.Model;

namespace Nabu.Recorder.Core.Recording;

/// <summary>
/// DSK-01: a line for each step in the recorder's preview, so the person can see what was recorded and delete a step
/// before it is uploaded. The guide's wording is the server's (StepTextGenerator); this is only a preview. A masked
/// value is never shown.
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
            EventTypes.Click => $"Click {target}",
            EventTypes.DoubleClick => $"Double-click {target}",
            EventTypes.Input when step.Control?.IsPassword == true => $"Enter password in {target}",
            EventTypes.Input when step.Masked || step.Value is null => $"Type a hidden value in {target}",
            EventTypes.Input => $"Type \"{step.Value}\" in {target}",
            EventTypes.Select => $"Select \"{step.Option ?? step.Value}\" in {target}",
            EventTypes.Check => $"{(step.Checked == false ? "Clear" : "Tick")} {target}",
            EventTypes.KeyPress when step.Keys is { } keys => $"Press {Chord(keys)}",
            EventTypes.KeyPress => "Press a key",
            EventTypes.SwitchWindow => $"Switch to {app}",
            EventTypes.Screenshot => $"Screenshot of {app}",
            EventTypes.ExcludedApp => $"Used {app}",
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
            ({ Length: > 0 }, { Length: > 0 }) => $"{name} ({type}) in {where}",
            ({ Length: > 0 }, _) => $"{name} in {where}",
            (_, { Length: > 0 }) => $"a {type} in {where}",
            _ => where,
        };
    }

    private static string Chord(KeyChord keys) =>
        string.Join('+', new[] { keys.Ctrl ? "Ctrl" : null, keys.Alt ? "Alt" : null, keys.Shift ? "Shift" : null, keys.Meta ? "Win" : null, keys.Key }.OfType<string>());
}
