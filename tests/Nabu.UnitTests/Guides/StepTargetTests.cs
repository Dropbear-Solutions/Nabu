using Nabu.Core.Guides;

namespace Nabu.UnitTests.Guides;

public sealed class StepTargetTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("""{"tag":"iframe","frameNotReached":true}""", true)]
    [InlineData("""{ "tag": "iframe", "frameNotReached" : true }""", true)]
    [InlineData("""{"tag":"iframe","frameNotReached":false}""", false)]
    [InlineData("""{"tag":"iframe","frameNotReached":"yes"}""", false)]
    [InlineData("""{"label":"frameNotReached"}""", false)]
    [InlineData("""["frameNotReached"]""", false)]
    [InlineData("""{"frameNotReached":tru""", false)]
    public void CAP_14_a_step_says_it_was_a_click_into_a_frame_that_was_not_reached_only_when_its_target_does(string? json, bool expected) =>
        StepTarget.FrameNotReached(json).Should().Be(expected);

    private static string MaskAnna(string text) => text.Replace("anna@example.com", "***", StringComparison.Ordinal);

    [Fact]
    public void PRV_06_a_web_target_has_its_label_text_and_selector_masked_and_the_rest_kept()
    {
        var json = """{"tag":"button","role":"button","label":"Send to anna@example.com","text":"anna@example.com","selector":"[title='anna@example.com']","boundingBox":{"x":1,"y":2,"width":3,"height":4}}""";

        var masked = StepTarget.Mask(json, MaskAnna);

        masked.Should().NotContain("anna@example.com");
        using var document = System.Text.Json.JsonDocument.Parse(masked!);
        var root = document.RootElement;
        root.GetProperty("label").GetString().Should().Be("Send to ***");
        root.GetProperty("text").GetString().Should().Be("***");
        root.GetProperty("selector").GetString().Should().Be("[title='***']");
        root.GetProperty("tag").GetString().Should().Be("button");
        root.GetProperty("boundingBox").GetProperty("width").GetInt32().Should().Be(3);
    }

    [Fact]
    public void PRV_06_a_desktop_target_has_its_control_name_masked_DSK_02()
    {
        var json = """{"app":{"processName":"outlook","name":"Outlook"},"control":{"name":"anna@example.com","controlType":"Edit"}}""";

        var masked = StepTarget.Mask(json, MaskAnna);

        using var document = System.Text.Json.JsonDocument.Parse(masked!);
        document.RootElement.GetProperty("control").GetProperty("name").GetString().Should().Be("***");
        document.RootElement.GetProperty("control").GetProperty("controlType").GetString().Should().Be("Edit");
        document.RootElement.GetProperty("app").GetProperty("name").GetString().Should().Be("Outlook");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("""{"tag":"button","label":"Save"}""")]
    public void PRV_06_a_target_with_nothing_to_mask_is_kept_as_it_is(string? json) =>
        StepTarget.Mask(json, MaskAnna).Should().Be(json);

    [Theory]
    [InlineData("""["anna@example.com"]""")]
    [InlineData("""{"label":"anna@exa""")]
    public void PRV_06_a_target_that_cannot_be_checked_is_dropped(string json) =>
        StepTarget.Mask(json, MaskAnna).Should().BeNull();
}
