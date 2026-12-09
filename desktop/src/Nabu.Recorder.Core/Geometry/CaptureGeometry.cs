namespace Nabu.Recorder.Core.Geometry;

/// <summary>DSK-03: what a screenshot shows.</summary>
public enum CaptureMode
{
    /// <summary>The whole monitor the click (or the window) is on.</summary>
    Monitor,

    /// <summary>The window, at its visible frame (DWMWA_EXTENDED_FRAME_BOUNDS), without the invisible resize borders.</summary>
    Window,

    /// <summary>A part of a monitor the person chose; cut from a capture of that monitor.</summary>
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
    /// Where to cut <paramref name="wanted"/> from a captured frame that shows <paramref name="captured"/> of the screen,
    /// relative to that frame; null when they do not overlap.
    /// </summary>
    public static PixelRect? CropWithin(PixelRect captured, PixelRect wanted)
    {
        var visible = wanted.Intersect(captured);
        return visible.IsEmpty ? null : visible.Offset(-captured.X, -captured.Y);
    }
}
