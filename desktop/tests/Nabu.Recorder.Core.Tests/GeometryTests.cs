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

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void DSK_03_where_the_picker_is_dragged_and_what_it_draws_are_the_same_physical_pixels_at_every_scale(double scale)
    {
        // The picker's window covers a monitor to the left of the primary one, so its top left is negative.
        var origin = new PixelPoint(-2560, -200);

        for (var physical = 0; physical < 400; physical += 7)
        {
            // WPF reports the mouse in logical units: the physical pixel divided by the window's scale.
            var point = Dpi.PointToPhysical(physical / scale, (physical + 3) / scale, scale, origin);
            point.Should().Be(new PixelPoint(origin.X + physical, origin.Y + physical + 3), "a pixel survives the trip through logical units");
        }

        var region = new PixelRect(origin.X + 301, origin.Y + 157, 641, 333);
        var drawn = Dpi.RectToLogical(region, scale, origin);
        Dpi.ToPhysical(drawn.X, drawn.Y, drawn.Width, drawn.Height, scale, origin).Should().Be(region, "the rectangle drawn covers exactly the region");
    }

    [Fact]
    public void DSK_03_a_drag_covers_both_corner_pixels_either_way_round_and_stays_on_the_monitor_it_started_on()
    {
        var primary = new MonitorInfo(new PixelRect(0, 0, 1920, 1080), 96, IsPrimary: true);
        var right = new MonitorInfo(new PixelRect(1920, 0, 2560, 1440), 144);
        var monitors = new[] { primary, right };

        CaptureGeometry.DragRectangle(monitors, new PixelPoint(100, 200), new PixelPoint(499, 399)).Should().Be(new PixelRect(100, 200, 400, 200));
        CaptureGeometry.DragRectangle(monitors, new PixelPoint(499, 399), new PixelPoint(100, 200)).Should().Be(new PixelRect(100, 200, 400, 200));
        CaptureGeometry.DragRectangle(monitors, new PixelPoint(1800, 100), new PixelPoint(2400, 1200)).Should().Be(
            new PixelRect(1800, 100, 120, 980), "a region does not span monitors");
        CaptureGeometry.DragRectangle(monitors, new PixelPoint(2000, 100), new PixelPoint(-50, -50)).Should().Be(new PixelRect(1920, 0, 81, 101));
    }

    [Theory]
    [InlineData(96, 31, false)]
    [InlineData(96, 32, true)]
    [InlineData(144, 47, false)]
    [InlineData(144, 48, true)]
    [InlineData(192, 63, false)]
    [InlineData(192, 64, true)]
    public void DSK_03_a_region_must_be_at_least_32_logical_pixels_a_side_so_a_click_is_not_a_region(int dpi, int side, bool taken)
    {
        var monitors = new[] { new MonitorInfo(new PixelRect(0, 0, 3840, 2160), dpi, IsPrimary: true) };

        var region = CaptureGeometry.ChosenRegion(monitors, new PixelRect(100, 100, side, 400));

        if (taken)
        {
            region.Should().Be(new CaptureArea(CaptureMode.Region, new PixelRect(100, 100, side, 400), Dpi.Scale(dpi)));
        }
        else
        {
            region.Should().BeNull();
        }
    }

    [Fact]
    public void DSK_03_the_region_chosen_last_time_is_offered_only_while_one_monitor_still_holds_all_of_it()
    {
        var before = new[] { new MonitorInfo(new PixelRect(0, 0, 1920, 1080), 96, IsPrimary: true), new MonitorInfo(new PixelRect(1920, 0, 1920, 1080), 120) };
        var after = new[] { new MonitorInfo(new PixelRect(0, 0, 1920, 1080), 96, IsPrimary: true) };
        var last = new PixelRect(2000, 100, 800, 600);

        CaptureGeometry.ChosenRegion(before, last).Should().Be(new CaptureArea(CaptureMode.Region, last, 1.25));
        CaptureGeometry.ChosenRegion(after, last).Should().BeNull("the monitor it was on is gone");
        CaptureGeometry.ChosenRegion(before, new PixelRect(1800, 100, 400, 400)).Should().BeNull("it spans two monitors");
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void DSK_03_in_a_region_a_control_lands_within_4_pixels_and_a_click_outside_has_no_screenshot(double scale)
    {
        // A monitor above the primary one; the person drags from (200, 100) to (840, 580) in the picker's logical units.
        var primary = new MonitorInfo(new PixelRect(0, 0, 1920, 1080), 96, IsPrimary: true);
        var above = new MonitorInfo(new PixelRect(-300, -(int)(1080 * scale), (int)(1920 * scale), (int)(1080 * scale)), Dpi.FromScale(scale));
        var monitors = new[] { primary, above };
        var origin = new PixelPoint(above.Bounds.X, above.Bounds.Y);
        var start = Dpi.PointToPhysical(200, 100, scale, origin);
        var end = Dpi.PointToPhysical(840, 580, scale, origin);
        var region = CaptureGeometry.ChosenRegion(monitors, CaptureGeometry.DragRectangle(monitors, start, end))!;

        region.Scale.Should().Be(scale);
        region.Bounds.Width.Should().BeCloseTo((int)(640 * scale), Tolerance);
        region.Bounds.Height.Should().BeCloseTo((int)(480 * scale), Tolerance);

        // A button at (300, 400) logical on that monitor, 120 x 32: at (100, 300) in the region, scaled.
        var button = Dpi.ToPhysical(300, 400, 120, 32, scale, origin);
        var area = CaptureGeometry.ForRegion(monitors, region.Bounds, PixelRect.At(button.Center))!;
        area.Bounds.Should().Be(region.Bounds);
        ShouldBeNear(area.ToImage(button)!.Value, new PixelRect((int)(100 * scale), (int)(300 * scale), (int)(120 * scale), (int)(32 * scale)));
        area.ToImage(button.Center)!.Value.Should().Be(area.ToImage(button)!.Value.Center);

        // A click outside, and a window that overlaps the region, which keeps its screenshot.
        var outside = Dpi.PointToPhysical(1000, 700, scale, origin);
        CaptureGeometry.ForRegion(monitors, region.Bounds, PixelRect.At(outside)).Should().BeNull();
        CaptureGeometry.ForRegion(monitors, region.Bounds, Dpi.ToPhysical(800, 500, 400, 300, scale, origin)).Should().Be(area);
    }

    [Theory]
    [InlineData("100,200,640,480", 100, 200, 640, 480)]
    [InlineData("-2560, -200, 800, 600", -2560, -200, 800, 600)]
    public void DSK_03_a_region_is_written_and_read_back_in_any_culture(string text, int x, int y, int width, int height)
    {
        PixelRect.TryParse(text, out var rect).Should().BeTrue();
        rect.Should().Be(new PixelRect(x, y, width, height));
        PixelRect.TryParse(rect.Format(), out var again).Should().BeTrue();
        again.Should().Be(rect);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1,2,3")]
    [InlineData("1,2,3,4,5")]
    [InlineData("a,b,c,d")]
    [InlineData("1.5,2,3,4")]
    [InlineData("10,10,0,40")]
    public void DSK_03_anything_else_is_not_a_region(string? text) => PixelRect.TryParse(text, out _).Should().BeFalse();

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
