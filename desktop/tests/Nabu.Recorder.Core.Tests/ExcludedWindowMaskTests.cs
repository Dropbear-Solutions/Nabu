using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Recording;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// DSK-07 (ADR 0085): in a screenshot of the screen, an excluded app's window is blacked out where it shows: beside the
/// window the step is in, or partly under it, but not where an opaque window covers it.
/// </summary>
public sealed class ExcludedWindowMaskTests
{
    private static readonly ExcludedApps Excluded = ExcludedApps.WithDefaults();

    // A monitor screenshot of the right-hand monitor of two: the image starts at x = 1920.
    private static readonly CaptureArea Monitor = new(CaptureMode.Monitor, new PixelRect(1920, 0, 1920, 1080), 1.0);

    [Fact]
    public void A_password_manager_beside_the_app_is_blacked_out_where_it_is_in_the_image()
    {
        var windows = new[]
        {
            Window("Excel", 1920, 0, 1000, 1080),
            Window("KeePassXC", 2920, 100, 1200, 600),
        };

        ExcludedWindowMask.Regions(Monitor, windows, Excluded).Should().Equal(new PixelRect(1000, 100, 920, 600));
    }

    [Fact]
    public void Only_what_opaque_windows_in_front_leave_uncovered_is_blacked_out()
    {
        var windows = new[]
        {
            Window("Excel", 1920, 0, 1000, 1080),
            Window("1Password", 2420, 200, 1000, 400),
        };

        ExcludedWindowMask.Regions(Monitor, windows, Excluded).Should().Equal(new PixelRect(1000, 200, 500, 400));
    }

    [Fact]
    public void A_window_wholly_behind_an_opaque_one_is_not_blacked_out()
    {
        var windows = new[]
        {
            Window("Excel", 1920, 0, 1920, 1080),
            Window("Bitwarden", 2000, 100, 800, 600),
        };

        ExcludedWindowMask.Regions(Monitor, windows, Excluded).Should().BeEmpty("nothing of it shows");
    }

    [Fact]
    public void A_window_in_front_that_lets_what_is_behind_show_through_covers_nothing()
    {
        var windows = new[]
        {
            Window("Overlay", 1920, 0, 1920, 1080) with { Opaque = false },
            Window("KeePass", 2000, 100, 800, 600),
        };

        ExcludedWindowMask.Regions(Monitor, windows, Excluded).Should().Equal(new PixelRect(80, 100, 800, 600));
    }

    [Fact]
    public void A_window_behind_the_excluded_one_changes_nothing_and_other_apps_are_left_alone()
    {
        var windows = new[]
        {
            Window("KeePass", 2000, 100, 800, 600),
            Window("Excel", 1920, 0, 1920, 1080),
            Window("Notepad", 3000, 0, 400, 400),
        };

        ExcludedWindowMask.Regions(Monitor, windows, Excluded).Should().Equal(new PixelRect(80, 100, 800, 600));
    }

    [Fact]
    public void Excluded_windows_outside_the_image_or_added_by_the_organisation_are_handled()
    {
        var excluded = ExcludedApps.WithDefaults(["Payroll*"]);
        var windows = new[]
        {
            Window("KeePass", 0, 0, 800, 600),
            Window("PayrollClient", 1800, 900, 400, 400),
        };

        ExcludedWindowMask.Regions(Monitor, windows, excluded).Should().Equal(new PixelRect(0, 900, 280, 180));
    }

    [Fact]
    public void Pieces_left_by_many_windows_in_front_are_all_blacked_out()
    {
        var rect = new PixelRect(0, 0, 100, 100);

        var pieces = ExcludedWindowMask.Uncovered(rect, [new PixelRect(40, 40, 20, 20)]);

        pieces.Should().HaveCount(4);
        pieces.Sum(p => p.Area).Should().Be((100 * 100) - (20 * 20), "everything but the covered square");
        pieces.Should().OnlyContain(p => rect.Contains(p) && !p.IntersectsWith(new PixelRect(40, 40, 20, 20)));
    }

    [Fact]
    public void A_window_cut_into_too_many_pieces_is_blacked_out_whole()
    {
        var rect = new PixelRect(0, 0, 1000, 1000);
        // A diagonal of small windows in front: each splits the piece it falls in into four.
        var covers = Enumerable.Range(0, 100).Select(i => new PixelRect(5 + (i * 9), 5 + (i * 9), 4, 4)).ToList();

        ExcludedWindowMask.Uncovered(rect, covers).Should().Equal(rect);
    }

    private static ScreenWindow Window(string program, int x, int y, int width, int height) =>
        new(x + y, program, new PixelRect(x, y, width, height));
}
