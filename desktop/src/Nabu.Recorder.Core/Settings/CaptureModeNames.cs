using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Properties;

namespace Nabu.Recorder.Core.Settings;

/// <summary>A capture mode and its name in the settings' list (L10N-01).</summary>
public sealed record CaptureModeOption(CaptureMode Mode, string Text);

/// <summary>L10N-01 (ADR 0085): the names the settings show for the capture modes, in the language Windows shows.</summary>
public static class CaptureModeNames
{
    public static string Of(CaptureMode mode) => mode switch
    {
        CaptureMode.Window => Strings.CaptureModeWindow,
        CaptureMode.Monitor => Strings.CaptureModeMonitor,
        CaptureMode.Region => Strings.CaptureModeRegion,
        _ => mode.ToString(),
    };

    /// <summary>Every mode with its name, in the enum's order.</summary>
    public static IReadOnlyList<CaptureModeOption> All() => [.. Enum.GetValues<CaptureMode>().Select(m => new CaptureModeOption(m, Of(m)))];
}
