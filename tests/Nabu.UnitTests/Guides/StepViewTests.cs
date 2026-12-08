using Nabu.Core.Guides;

namespace Nabu.UnitTests.Guides;

/// <summary>IMG-08: the JSON layers stored next to each original screenshot.</summary>
public sealed class StepViewTests
{
    [Fact]
    public void A_view_round_trips_through_json()
    {
        var view = new StepView
        {
            Highlight = new ImageRect(10, 20, 30, 40),
            HighlightVisible = false,
            Crop = new ImageRect(0, 0, 200, 100),
            Blurs = [new ImageRect(5, 5, 50, 10)],
        };

        var json = view.ToJson();

        json.Should().Contain("\"version\":2").And.Contain("\"highlightVisible\":false");
        StepView.Parse(json).Should().BeEquivalentTo(view);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void Missing_or_unreadable_stored_views_are_the_default(string? json) =>
        StepView.Parse(json).Should().BeEquivalentTo(StepView.Default);

    [Fact]
    public void Client_views_with_bad_json_or_too_many_blurs_are_refused()
    {
        StepView.TryParse("{\"blurs\":[{\"x\":1}", out _).Should().BeFalse();
        StepView.TryParse("{\"blurs\":null}", out _).Should().BeFalse();
        StepView.TryParse("{\"blurs\":[null]}", out _).Should().BeFalse();
        var many = "{\"blurs\":[" + string.Join(',', Enumerable.Repeat("{\"x\":1,\"y\":1,\"width\":2,\"height\":2}", StepView.MaxBlurs + 1)) + "]}";
        StepView.TryParse(many, out _).Should().BeFalse();
        StepView.TryParse(new string(' ', Step.ViewJsonMaxLength + 1) + "{}", out _).Should().BeFalse();

        StepView.TryParse("{\"crop\":{\"x\":1,\"y\":2,\"width\":30,\"height\":40}}", out var view).Should().BeTrue();
        view.Crop.Should().Be(new ImageRect(1, 2, 30, 40));
    }

    [Fact]
    public void Normalize_clamps_rectangles_to_the_image_and_drops_empty_ones()
    {
        var view = new StepView
        {
            Highlight = new ImageRect(-10, -10, 30, 30),
            Crop = new ImageRect(90, 90, 100, 100),
            Blurs = [new ImageRect(50, 50, 100, 100), new ImageRect(200, 200, 10, 10), new ImageRect(0, 0, 0, 5)],
        };

        var normal = view.Normalize(100, 100);

        normal.Highlight.Should().Be(new ImageRect(0, 0, 20, 20));
        normal.Crop.Should().BeNull("a 10 × 10 crop is smaller than the minimum");
        normal.Blurs.Should().Equal(new ImageRect(50, 50, 50, 50));
    }

    [Fact]
    public void Normalize_survives_overflowing_coordinates() =>
        new StepView { Blurs = [new ImageRect(int.MaxValue - 1, 0, int.MaxValue, 10)] }.Normalize(100, 100).Blurs.Should().BeEmpty();

    [Fact]
    public void IsEmpty_is_true_only_when_the_view_changes_nothing()
    {
        StepView.Default.IsEmpty.Should().BeTrue();
        new StepView { Highlight = new ImageRect(1, 1, 5, 5), HighlightVisible = false }.IsEmpty.Should().BeTrue();
        new StepView { Highlight = new ImageRect(1, 1, 5, 5) }.IsEmpty.Should().BeFalse();
        new StepView { Blurs = [new ImageRect(1, 1, 5, 5)] }.IsEmpty.Should().BeFalse();
    }

    [Fact]
    public void The_rendered_size_is_the_crop_or_the_whole_image()
    {
        StepView.Default.RenderedSize(1280, 800).Should().Be((1280, 800));
        new StepView { Crop = new ImageRect(100, 50, 400, 300) }.RenderedSize(1280, 800).Should().Be((400, 300));
        new StepView { Crop = new ImageRect(1000, 600, 900, 900) }.RenderedSize(1280, 800).Should().Be((280, 200), "the crop is clamped to the image");
        new StepView { Crop = new ImageRect(0, 0, 4, 4) }.RenderedSize(1280, 800).Should().Be((1280, 800), "a crop that is too small is ignored");
    }
}
