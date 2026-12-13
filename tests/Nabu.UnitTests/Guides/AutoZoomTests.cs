using System.Text.RegularExpressions;
using Nabu.Core.Guides;

namespace Nabu.UnitTests.Guides;

/// <summary>
/// IMG-02 and GEN-05 (ADR 0033): the crop that zooms to a highlight, made by the image editor's "Zoom to highlight"
/// button and suggested when a guide is generated in a workspace with auto zoom on.
/// </summary>
public sealed partial class AutoZoomTests
{
    [Theory]
    [InlineData(100, 50, 80, 30, 1280, 720, 7, 0, 267, 150)] // a button: 60 px around it, widened to 16:9, pushed down onto the image
    [InlineData(600, 400, 20, 20, 1000, 600, 527, 360, 167, 100)] // a small target gets at least 40 px around it
    [InlineData(500, 500, 200, 40, 2000, 2000, 350, 270, 500, 500)] // wider than the screenshot's shape: made taller
    [InlineData(1200, 680, 60, 30, 1280, 720, 1067, 600, 213, 120)] // in a corner: moved inside the image
    [InlineData(301, 100, 41, 41, 1000, 500, 201, 60, 242, 121)] // 200.5 rounds up, as JavaScript's Math.round does
    [InlineData(10, 100, 40, 300, 1280, 720, 0, 0, 1280, 720)] // a tall panel: the whole screenshot
    public void The_crop_surrounds_the_highlight_in_the_shape_of_the_screenshot(
        int x, int y, int width, int height, int imageWidth, int imageHeight, int cropX, int cropY, int cropWidth, int cropHeight) =>
        StepView.ZoomToHighlight(new ImageRect(x, y, width, height), imageWidth, imageHeight).Should().Be(new ImageRect(cropX, cropY, cropWidth, cropHeight));

    [Fact]
    public void There_is_no_crop_for_an_empty_highlight_or_a_tiny_image()
    {
        StepView.ZoomToHighlight(new ImageRect(10, 10, 0, 20), 1280, 720).Should().BeNull();
        StepView.ZoomToHighlight(new ImageRect(2000, 10, 20, 20), 1280, 720).Should().BeNull("the highlight is outside the image");
        StepView.ZoomToHighlight(new ImageRect(1, 1, 5, 5), StepView.MinCropSize - 1, 720).Should().BeNull();
    }

    [Fact]
    public void A_crop_is_always_inside_the_image_and_keeps_the_highlight_in_view()
    {
        var random = new Random(20261207);
        for (var i = 0; i < 2000; i++)
        {
            var imageWidth = random.Next(StepView.MinCropSize, 3000);
            var imageHeight = random.Next(StepView.MinCropSize, 3000);
            var width = random.Next(1, imageWidth + 1);
            var height = random.Next(1, imageHeight + 1);
            var highlight = new ImageRect(random.Next(0, imageWidth - width + 1), random.Next(0, imageHeight - height + 1), width, height);

            var crop = StepView.ZoomToHighlight(highlight, imageWidth, imageHeight)!;

            crop.Should().NotBeNull();
            (crop.X >= 0 && crop.Y >= 0 && crop.Right <= imageWidth && crop.Bottom <= imageHeight).Should().BeTrue($"{crop} fits {imageWidth} × {imageHeight}");
            (crop.Width >= StepView.MinCropSize && crop.Height >= StepView.MinCropSize).Should().BeTrue($"{crop} is not too small");
            (crop.X <= highlight.X + 1 && crop.Right >= highlight.Right - 1 && crop.Y <= highlight.Y + 1 && crop.Bottom >= highlight.Bottom - 1)
                .Should().BeTrue($"{crop} shows all of {highlight} on {imageWidth} × {imageHeight}");
            crop.Should().Be(new StepView { Crop = crop }.Normalize(imageWidth, imageHeight).Crop, "the crop is stored as it is");
        }
    }

    [Fact]
    public void Auto_zoom_crops_to_the_highlight_and_keeps_every_other_layer()
    {
        var view = new StepView { Highlight = new ImageRect(100, 50, 80, 30), Blurs = [new ImageRect(5, 5, 10, 10)] };

        var zoomed = view.WithAutoZoom(1280, 720);

        zoomed.Crop.Should().Be(new ImageRect(7, 0, 267, 150));
        zoomed.Should().BeEquivalentTo(view, o => o.Excluding(v => v.Crop));
    }

    [Fact]
    public void Auto_zoom_leaves_views_without_a_visible_highlight_or_with_a_crop_alone()
    {
        StepView.Default.WithAutoZoom(1280, 720).Should().BeSameAs(StepView.Default, "a navigation step has no highlight");
        var hidden = new StepView { Highlight = new ImageRect(100, 50, 80, 30), HighlightVisible = false };
        hidden.WithAutoZoom(1280, 720).Should().BeSameAs(hidden);
        var cropped = new StepView { Highlight = new ImageRect(100, 50, 80, 30), Crop = new ImageRect(0, 0, 640, 360) };
        cropped.WithAutoZoom(1280, 720).Should().BeSameAs(cropped);
    }

    [Fact]
    public void Auto_zoom_makes_no_crop_that_would_show_nearly_the_whole_screenshot()
    {
        // 942 of 1280 pixels (74%): a zoom worth making.
        var panel = new StepView { Highlight = new ImageRect(510, 290, 260, 140) };
        panel.WithAutoZoom(1280, 720).Crop.Should().Be(new ImageRect(169, 95, 942, 530));

        // 1067 of 1280 pixels (83%): more than AutoZoomMaxShare, so the screenshot stays whole.
        var larger = new StepView { Highlight = new ImageRect(490, 285, 300, 150) };
        StepView.ZoomToHighlight(larger.Highlight!, 1280, 720)!.Width.Should().Be(1067);
        larger.WithAutoZoom(1280, 720).Crop.Should().BeNull();

        new StepView { Highlight = new ImageRect(10, 100, 40, 300) }.WithAutoZoom(1280, 720).Crop.Should().BeNull("the crop would be the whole screenshot");
    }

    [Fact]
    public void GEN05_the_suggested_crop_is_the_auto_zoom_crop_kept_apart_from_the_crop()
    {
        var view = new StepView { Highlight = new ImageRect(100, 50, 80, 30), Blurs = [new ImageRect(5, 5, 10, 10)] };

        var suggested = view.WithSuggestedCrop(1280, 720);

        suggested.SuggestedCrop.Should().Be(view.WithAutoZoom(1280, 720).Crop).And.Be(new ImageRect(7, 0, 267, 150));
        suggested.Crop.Should().BeNull("only a workspace with auto zoom on applies it");
        suggested.Should().BeEquivalentTo(view, o => o.Excluding(v => v.SuggestedCrop));

        // A crop of the view's own does not stop the suggestion, and auto zoom applies the same crop.
        var cropped = view with { Crop = new ImageRect(0, 0, 640, 360) };
        cropped.WithSuggestedCrop(1280, 720).SuggestedCrop.Should().Be(new ImageRect(7, 0, 267, 150));
        suggested.WithAutoZoom(1280, 720).Crop.Should().Be(suggested.SuggestedCrop);
    }

    [Fact]
    public void GEN05_no_crop_is_suggested_without_a_visible_highlight_or_for_nearly_the_whole_screenshot()
    {
        StepView.Default.WithSuggestedCrop(1280, 720).Should().BeSameAs(StepView.Default, "a navigation step has no highlight");
        var hidden = new StepView { Highlight = new ImageRect(100, 50, 80, 30), HighlightVisible = false };
        hidden.WithSuggestedCrop(1280, 720).Should().BeSameAs(hidden);
        var larger = new StepView { Highlight = new ImageRect(490, 285, 300, 150) };
        larger.WithSuggestedCrop(1280, 720).SuggestedCrop.Should().BeNull("it would keep 83% of the width");
    }

    [Fact]
    public void GEN05_a_suggested_crop_is_stored_clamped_and_views_from_before_it_read_without_one()
    {
        var view = new StepView { Highlight = new ImageRect(100, 50, 80, 30) }.WithSuggestedCrop(1280, 720);
        var json = view.Normalize(1280, 720).ToJson();

        json.Should().Contain("\"version\":3").And.Contain("\"suggestedCrop\":{\"x\":7,\"y\":0,\"width\":267,\"height\":150,");
        StepView.Parse(json).SuggestedCrop.Should().Be(new ImageRect(7, 0, 267, 150));
        (view with { SuggestedCrop = new ImageRect(1270, 0, 400, 300) }).Normalize(1280, 720).SuggestedCrop.Should().BeNull("10 pixels wide is too small a crop");
        (view with { SuggestedCrop = new ImageRect(-20, -20, 300, 300) }).Normalize(1280, 720).SuggestedCrop.Should().Be(new ImageRect(0, 0, 280, 280));

        // A view of version 2, stored before suggestions, reads as it was: no suggestion, the same layers.
        var stored = """{"version":2,"highlight":{"x":100,"y":50,"width":80,"height":30},"highlightVisible":true,"crop":{"x":7,"y":0,"width":267,"height":150}}""";
        var old = StepView.Parse(stored);
        old.SuggestedCrop.Should().BeNull();
        old.Crop.Should().Be(new ImageRect(7, 0, 267, 150));
        old.Version.Should().Be(2);
        StepView.TryParse(stored, out var sent).Should().BeTrue();
        sent.Should().BeEquivalentTo(old);
    }

    [Fact]
    public void The_image_editor_zooms_by_the_same_rule()
    {
        // StepView.ZoomToHighlight is zoomToHighlight() in C#; this catches a change made on one side only.
        var script = File.ReadAllText(Path.Combine(FindRoot(), "src", "Nabu.Web", "wwwroot", "js", "pages", "image-editor.js"));
        var body = ZoomFunction().Match(script);
        body.Success.Should().BeTrue("image-editor.js should still have zoomToHighlight()");
        var code = Regex.Replace(body.Value, @"\s+", " ");

        code.Should().Contain("const padding = Math.max(40, Math.round(Math.max(h.width, h.height) * 0.75));")
            .And.Contain("let width = h.width + padding * 2;")
            .And.Contain("const aspect = session.width / session.height;")
            .And.Contain("if (width / height < aspect) { width = height * aspect; } else { height = width / aspect; }")
            .And.Contain("clampRect({ x: h.x + h.width / 2 - width / 2, y: h.y + h.height / 2 - height / 2, width: width, height: height }, MIN_CROP)");
        script.Should().Contain("const MIN_CROP = 16; // StepView.MinCropSize");
        StepView.MinCropSize.Should().Be(16);
    }

    private static string FindRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Nabu.sln")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (with Nabu.sln) was not found.");
    }

    [GeneratedRegex(@"function zoomToHighlight\(\) \{.*?\n  \}", RegexOptions.Singleline)]
    private static partial Regex ZoomFunction();
}
