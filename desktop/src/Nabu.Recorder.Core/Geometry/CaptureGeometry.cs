namespace Nabu.Recorder.Core.Geometry;

/// <summary>DSK-03: what a screenshot shows.</summary>
public enum CaptureMode
{
    /// <summary>The whole monitor the click (or the window) is on.</summary>
    Monitor,

    /// <summary>The window, at its visible frame (DWMWA_EXTENDED_FRAME_BOUNDS), without the invisible resize borders.</summary>
    Window,

    /// <summary>
    /// A part of a monitor the person drags out when the recording starts; cut from a capture of that monitor. A step
    /// about something outside it has no screenshot.
    /// </summary>
    Region,
}

/// <summary>A monitor of the virtual screen, in physical pixels, with its DPI (DSK-04).</summary>
public sealed record MonitorInfo(PixelRect Bounds, int Dpi, bool IsPrimary = false, string? DeviceName = null)
{
    public double Scale => Geometry.Dpi.Scale(Dpi);
}

/// <summary>
/// DSK-03, DSK-04: the part of the virtual screen a screenshot shows (<see cref="Bounds"/>, physical pixels; the image
/// is exactly that size) and the scale of the monitor it is on. Everything a step says about the screen is turned into
/// pixels of the image with <see cref="ToImage(PixelRect)"/> and <see cref="ToImage(PixelPoint)"/>.
/// </summary>
public sealed record CaptureArea(CaptureMode Mode, PixelRect Bounds, double Scale)
{
    public PixelSize ImageSize => Bounds.Size;

    /// <summary>A rectangle on the screen, relative to the image and cut to it; null when it is not in the image.</summary>
    public PixelRect? ToImage(PixelRect screen)
    {
        var visible = screen.Intersect(Bounds);
        return visible.IsEmpty ? null : visible.Offset(-Bounds.X, -Bounds.Y);
    }

    /// <summary>A point on the screen, relative to the image; null when it is not in the image.</summary>
    public PixelPoint? ToImage(PixelPoint screen) => Bounds.Contains(screen) ? screen.Offset(-Bounds.X, -Bounds.Y) : null;
}

/// <summary>DSK-03: which part of the screen each capture mode takes, and where to cut a region from its monitor.</summary>
public static class CaptureGeometry
{
    /// <summary>DSK-03: the smallest region the picker takes, in logical pixels a side, so that a click is not taken for a region.</summary>
    public const int MinimumRegionSide = 32;

    /// <summary>The monitor that holds <paramref name="point"/>, else the nearest one (a point between monitors).</summary>
    public static MonitorInfo? MonitorAt(IReadOnlyList<MonitorInfo> monitors, PixelPoint point)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        MonitorInfo? nearest = null;
        var best = long.MaxValue;
        foreach (var monitor in monitors)
        {
            if (monitor.Bounds.Contains(point))
            {
                return monitor;
            }

            var dx = (long)Math.Max(Math.Max(monitor.Bounds.X - point.X, point.X - (monitor.Bounds.Right - 1)), 0);
            var dy = (long)Math.Max(Math.Max(monitor.Bounds.Y - point.Y, point.Y - (monitor.Bounds.Bottom - 1)), 0);
            var distance = (dx * dx) + (dy * dy);
            if (distance < best)
            {
                best = distance;
                nearest = monitor;
            }
        }

        return nearest;
    }

    /// <summary>The monitor with most of <paramref name="rect"/> on it (as Windows' MonitorFromRect), else the nearest.</summary>
    public static MonitorInfo? MonitorFor(IReadOnlyList<MonitorInfo> monitors, PixelRect rect)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        var best = monitors.Select(m => (Monitor: m, Area: m.Bounds.Intersect(rect).Area)).Where(m => m.Area > 0).OrderByDescending(m => m.Area).FirstOrDefault();
        return best.Monitor ?? MonitorAt(monitors, rect.Center);
    }

    /// <summary>Monitor mode: the monitor the click is on.</summary>
    public static CaptureArea? ForMonitor(IReadOnlyList<MonitorInfo> monitors, PixelPoint point) =>
        MonitorAt(monitors, point) is { } monitor ? new CaptureArea(CaptureMode.Monitor, monitor.Bounds, monitor.Scale) : null;

    /// <summary>
    /// Window mode: the window's visible frame. Windows.Graphics.Capture draws the whole window even where it is off
    /// screen or covered, so the frame is not cut to the monitors. The scale is the monitor the window is mostly on.
    /// </summary>
    public static CaptureArea? ForWindow(IReadOnlyList<MonitorInfo> monitors, PixelRect frame)
    {
        if (frame.IsEmpty)
        {
            return null;
        }

        var monitor = MonitorFor(monitors, frame);
        return new CaptureArea(CaptureMode.Window, frame, monitor?.Scale ?? 1);
    }

    /// <summary>Region mode: the region, cut to the monitor that holds most of it (a region does not span monitors).</summary>
    public static CaptureArea? ForRegion(IReadOnlyList<MonitorInfo> monitors, PixelRect region)
    {
        if (region.IsEmpty || MonitorFor(monitors, region) is not { } monitor)
        {
            return null;
        }

        var visible = region.Intersect(monitor.Bounds);
        return visible.IsEmpty ? null : new CaptureArea(CaptureMode.Region, visible, monitor.Scale);
    }

    /// <summary>
    /// DSK-03, region mode: the region chosen at the start, cut to its monitor as the monitors are now, for a step about
    /// <paramref name="about"/> (the click as one pixel, the control or the window). Null when that is wholly outside the
    /// region: the step is kept, without a screenshot, so the screenshots never show more than the person chose.
    /// </summary>
    public static CaptureArea? ForRegion(IReadOnlyList<MonitorInfo> monitors, PixelRect region, PixelRect about) =>
        ForRegion(monitors, region) is { } area && area.Bounds.IntersectsWith(about) ? area : null;

    /// <summary>
    /// DSK-03: the rectangle a drag from <paramref name="start"/> to <paramref name="end"/> covers, in physical pixels on
    /// the virtual screen, either corner first and both corner pixels in it, cut to the monitor the drag started on (a
    /// region does not span monitors).
    /// </summary>
    public static PixelRect DragRectangle(IReadOnlyList<MonitorInfo> monitors, PixelPoint start, PixelPoint end)
    {
        if (MonitorAt(monitors, start) is not { } monitor)
        {
            return default;
        }

        var dragged = PixelRect.FromEdges(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Max(start.X, end.X) + 1, Math.Max(start.Y, end.Y) + 1);
        return dragged.Intersect(monitor.Bounds);
    }

    /// <summary>
    /// DSK-03, DSK-04: <paramref name="rect"/> as the region of a recording: in physical pixels, with the scale of the
    /// monitor it is on. Null when no monitor holds all of it (the region chosen last time, after the monitors changed)
    /// or when it is smaller than <see cref="MinimumRegionSide"/> at that monitor's scale.
    /// </summary>
    public static CaptureArea? ChosenRegion(IReadOnlyList<MonitorInfo> monitors, PixelRect rect)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (rect.IsEmpty || monitors.FirstOrDefault(m => m.Bounds.Contains(rect)) is not { } monitor)
        {
            return null;
        }

        var minimum = Dpi.ToPhysical(MinimumRegionSide, monitor.Scale);
        return rect.Width >= minimum && rect.Height >= minimum ? new CaptureArea(CaptureMode.Region, rect, monitor.Scale) : null;
    }

    /// <summary>
    /// Where to cut <paramref name="wanted"/> from a captured frame that shows <paramref name="captured"/> of the screen,
    /// relative to that frame; null when they do not overlap.
    /// </summary>
    public static PixelRect? CropWithin(PixelRect captured, PixelRect wanted)
    {
        var visible = wanted.Intersect(captured);
        return visible.IsEmpty ? null : visible.Offset(-captured.X, -captured.Y);
    }
}
