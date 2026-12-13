using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Localization;

namespace Nabu.UnitTests.Guides;

/// <summary>EDT-07 (ADR 0077): callouts inside a step's text, as readers see them.</summary>
public sealed class CalloutsTests
{
    private static readonly IStringLocalizer English = new NeutralStringLocalizer();

    [Fact]
    public void EDT07_a_callout_in_a_step_says_what_it_is_in_words_and_is_a_note()
    {
        const string Stored = "<p>Open Settings.</p><div class=\"nabu-callout\" data-callout=\"warning\"><p>Save first.</p></div>";

        Callouts.ForReaders(Stored, English).Should().Be(
            "<p>Open Settings.</p><div class=\"callout callout-warning\" role=\"note\"><strong class=\"callout-label\">Warning</strong><p>Save first.</p></div>");
        Callouts.ForReaders(Stored, English, icons: true, labelTag: "div").Should().Contain(
            "<div class=\"callout-label\"><i class=\"bi bi-exclamation-triangle me-1\" aria-hidden=\"true\"></i>Warning</div>");
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("<p>Just text</p>", "<p>Just text</p>")]
    [InlineData("<ul><li><div class=\"nabu-callout\" data-callout=\"tip\">Not at the top</div></li></ul>", "<ul><li><div class=\"nabu-callout\" data-callout=\"tip\">Not at the top</div></li></ul>")]
    public void EDT07_text_without_callouts_is_left_as_it_is(string? html, string expected) =>
        Callouts.ForReaders(html, English).Should().Be(expected);

    [Theory]
    [InlineData("tip", CalloutStyle.Tip)]
    [InlineData(" Note ", CalloutStyle.Note)]
    [InlineData("WARNING", CalloutStyle.Warning)]
    [InlineData("danger", CalloutStyle.Danger)]
    [InlineData("info", null)]
    [InlineData(null, null)]
    public void EDT07_styles_are_read_by_name(string? name, CalloutStyle? expected) =>
        Callouts.Parse(name).Should().Be(expected);
}
