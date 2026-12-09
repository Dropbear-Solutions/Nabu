using Nabu.Recorder.Core.Geometry;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// DSK-03, DSK-04: what each capture mode shows, and where a control drawn at 100 %, 150 % and 200 % lands in the
/// screenshot: within 4 pixels of where it is drawn, on the primary monitor and on one to its left.
/// </summary>
public sealed class GeometryTests
{
    private const int Tolerance = 4;

    [Theory]
    [InlineData(96, 1.0)]
    [InlineData(144, 1.5)]
    [InlineData(192, 2.0)]
    [InlineData(120, 1.25)]
    public void Scale_follows_the_monitors_DPI(int dpi, double scale)
    {
        Dpi.Scale(dpi).Should().Be(scale);
        Dpi.FromScale(scale).Should().Be(dpi);
        Dpi.Scale(0).Should().Be(1, "a DPI Windows could not read counts as 100 %");
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void A_control_lands_in_a_monitor_screenshot_within_4_pixels_at_every_scale(double scale)
    {
        // A secondary monitor to the left of the primary one has negative coordinates.
        var primary = new MonitorInfo(new PixelRect(0, 0, 2560, 1440), Dpi.FromScale(scale), IsPrimary: true);
        var left = new MonitorInfo(new PixelRect(-1920, 0, 1920, 1080), Dpi.FromScale(scale));
        var monitors = new[] { primary, left };

        foreach (var monitor in monitors)
        {
            // The test app's "Save" button: 120 x 32 at (300, 240) in logical pixels from the monitor's top left.
            var button = Dpi.ToPhysical(300, 240, 120, 32, scale, new PixelPoint(monitor.Bounds.X, monitor.Bounds.Y));
            var area = CaptureGeometry.ForMonitor(monitors, button.Center)!;

            area.Bounds.Should().Be(monitor.Bounds);
            area.Scale.Should().Be(scale);
            var inImage = area.ToImage(button)!.Value;
            ShouldBeNear(inImage, new PixelRect((int)(300 * scale), (int)(240 * scale), (int)(120 * scale), (int)(32 * scale)));
            area.ToImage(button.Center)!.Value.Should().Be(inImage.Center);
        }
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void A_control_lands_in_a_window_screenshot_within_4_pixels_at_every_scale(double scale)
    {
        var monitors = new[] { new MonitorInfo(new PixelRect(0, 0, 3840, 2160), Dpi.FromScale(scale), IsPrimary: true) };
        var frame = Dpi.ToPhysical(100, 50, 800, 600, scale);
        var button = Dpi.ToPhysical(100 + 20, 50 + 500, 90, 28, scale);

        var area = CaptureGeometry.ForWindow(monitors, frame)!;

        area.Mode.Should().Be(CaptureMode.Window);
        area.ImageSize.Should().Be(frame.Size);
        ShouldBeNear(area.ToImage(button)!.Value, new PixelRect((int)(20 * scale), (int)(500 * scale), (int)(90 * scale), (int)(28 * scale)));
    }

    [Fact]
    public void A_window_partly_off_screen_is_captured_whole_and_a_control_outside_it_is_not_in_the_image()
    {
        var monitors = new[] { new MonitorInfo(new PixelRect(0, 0, 1920, 1080), 96) };
        var frame = new PixelRect(-200, 100, 800, 600);

        var area = CaptureGeometry.ForWindow(monitors, frame)!;

        area.Bounds.Should().Be(frame, "Windows.Graphics.Capture draws the whole window");
        area.ToImage(new PixelRect(1000, 100, 50, 50)).Should().BeNull();
        area.ToImage(new PixelRect(550, 650, 100, 100)).Should().Be(new PixelRect(750, 550, 50, 50), "a control is cut to the image");
    }

    [Fact]
    public void A_region_is_cut_to_the_monitor_that_holds_most_of_it_and_from_that_monitors_frame()
    {
        var primary = new MonitorInfo(new PixelRect(0, 0, 1920, 1080), 96);
        var right = new MonitorInfo(new PixelRect(1920, -200, 2560, 1440), 144);
        var region = new PixelRect(1800, 100, 1000, 500);

        var area = CaptureGeometry.ForRegion([primary, right], region)!;

        area.Bounds.Should().Be(new PixelRect(1920, 100, 880, 500));
        area.Scale.Should().Be(1.5);
        CaptureGeometry.CropWithin(right.Bounds, area.Bounds).Should().Be(new PixelRect(0, 300, 880, 500));
    }

    [Fact]
    public void A_point_between_monitors_belongs_to_the_nearest()
    {
        var a = new MonitorInfo(new PixelRect(0, 0, 1920, 1080), 96);
        var b = new MonitorInfo(new PixelRect(1920, 200, 1920, 1080), 96);

        CaptureGeometry.MonitorAt([a, b], new PixelPoint(2000, 190)).Should().Be(b);
        CaptureGeometry.MonitorAt([a, b], new PixelPoint(1000, 1200)).Should().Be(a);
        CaptureGeometry.MonitorAt([], new PixelPoint(0, 0)).Should().BeNull();
    }

    [Fact]
    public void Rectangles_intersect_unite_and_inflate()
    {
        var a = new PixelRect(0, 0, 100, 100);
        var b = new PixelRect(50, 60, 100, 100);

        a.Intersect(b).Should().Be(new PixelRect(50, 60, 50, 40));
        a.Union(b).Should().Be(new PixelRect(0, 0, 150, 160));
        a.Intersect(new PixelRect(200, 200, 5, 5)).IsEmpty.Should().BeTrue();
        a.Inflate(3).Should().Be(new PixelRect(-3, -3, 106, 106));
        a.Contains(new PixelPoint(100, 50)).Should().BeFalse("the right edge is outside");
    }

    private static void ShouldBeNear(PixelRect actual, PixelRect expected)
    {
        actual.X.Should().BeCloseTo(expected.X, Tolerance);
        actual.Y.Should().BeCloseTo(expected.Y, Tolerance);
        actual.Width.Should().BeCloseTo(expected.Width, Tolerance);
        actual.Height.Should().BeCloseTo(expected.Height, Tolerance);
    }
}
