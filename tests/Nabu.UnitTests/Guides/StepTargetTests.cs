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
}
