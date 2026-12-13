namespace Nabu.Recorder.Core.Geometry;

/// <summary>
/// DSK-04 (ADR 0068): the recorder is Per-Monitor V2 DPI aware, so Windows gives it physical pixels everywhere: the
/// mouse hook, window rectangles, DWM frame bounds, UI Automation bounding rectangles and captured frames. Steps carry
/// physical pixels relative to their screenshot and the monitor's scale. These helpers convert what still comes in
/// logical (96 DPI) units, such as sizes the recorder chooses itself.
/// </summary>
public static class Dpi
{
    /// <summary>The DPI of a monitor at 100 %.</summary>
    public const int Default = 96;

    /// <summary>The scale of a monitor: 1 at 96 DPI, 1.5 at 144, 2 at 192.</summary>
    public static double Scale(int dpi) => dpi > 0 ? dpi / (double)Default : 1;

    /// <summary>The DPI for a scale, as Windows reports it.</summary>
    public static int FromScale(double scale) => (int)Math.Round(Default * (scale > 0 ? scale : 1), MidpointRounding.AwayFromZero);

    public static int ToPhysical(double logical, double scale) => (int)Math.Round(logical * Positive(scale), MidpointRounding.AwayFromZero);

    public static double ToLogical(int physical, double scale) => physical / Positive(scale);

    /// <summary>
    /// A rectangle in logical units on a monitor whose top left is <paramref name="monitorOrigin"/> (physical), as the
    /// physical rectangle on the virtual screen. Edges are rounded, not the size, so neighbouring rectangles still meet.
    /// </summary>
    public static PixelRect ToPhysical(double x, double y, double width, double height, double scale, PixelPoint monitorOrigin = default)
    {
        var left = ToPhysical(x, scale);
        var top = ToPhysical(y, scale);
        var right = ToPhysical(x + width, scale);
        var bottom = ToPhysical(y + height, scale);
        return PixelRect.FromEdges(left, top, right, bottom).Offset(monitorOrigin.X, monitorOrigin.Y);
    }

    /// <summary>
    /// DSK-03: a point in logical units of a window whose top left is <paramref name="windowOrigin"/> (physical), such as
    /// where the mouse is over the region picker, as the physical pixel on the virtual screen.
    /// </summary>
    public static PixelPoint PointToPhysical(double x, double y, double scale, PixelPoint windowOrigin) =>
        new(windowOrigin.X + ToPhysical(x, scale), windowOrigin.Y + ToPhysical(y, scale));

    /// <summary>
    /// DSK-03: a physical rectangle on the virtual screen in logical units of a window whose top left is
    /// <paramref name="windowOrigin"/> (physical), such as the region the picker draws.
    /// </summary>
    public static LogicalRect RectToLogical(PixelRect rect, double scale, PixelPoint windowOrigin) =>
        new(ToLogical(rect.X - windowOrigin.X, scale), ToLogical(rect.Y - windowOrigin.Y, scale), ToLogical(rect.Width, scale), ToLogical(rect.Height, scale));

    private static double Positive(double scale) => scale > 0 ? scale : 1;
}

/// <summary>A rectangle in logical units (96 per inch, WPF's device-independent pixels), relative to a window.</summary>
public readonly record struct LogicalRect(double X, double Y, double Width, double Height);
