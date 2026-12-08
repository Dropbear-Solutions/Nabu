using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Localization;

namespace Nabu.UnitTests.Guides;

/// <summary>A11Y-03 (ADR 0067): a screenshot is described by what its step says.</summary>
public sealed class ScreenshotTextTests
{
    private static readonly IStringLocalizer English = new NeutralStringLocalizer();

    [Fact]
    public void The_alternative_text_says_what_the_step_says() =>
        ScreenshotText.Alt(English, 3, "Click the Save button").Should().Be("Screenshot of step 3: Click the Save button");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void A_step_without_text_keeps_its_number(string? text) =>
        ScreenshotText.Alt(English, 2, text).Should().Be("Screenshot of step 2");

    [Fact]
    public void Line_breaks_are_collapsed_and_long_text_is_cut()
    {
        ScreenshotText.Alt(English, 1, "Open the menu.\n\nThen   choose Export.").Should().Be("Screenshot of step 1: Open the menu. Then choose Export.");

        var long_ = ScreenshotText.Alt(English, 1, new string('a', 400));
        long_.Should().Be("Screenshot of step 1: " + new string('a', ScreenshotText.MaxStepTextLength - 1) + "…");
    }
}
