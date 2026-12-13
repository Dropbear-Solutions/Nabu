using Nabu.Core.Guides;
using Nabu.Core.Imports;

namespace Nabu.UnitTests.Imports;

/// <summary>EXP-10 (ADR 0089): putting an imported file's blocks together as a guide, and its text as Nabu stores it.</summary>
public sealed class ImportedGuideTests
{
    [Fact]
    public void The_first_heading_is_the_title_text_before_the_steps_the_description_and_pictures_the_screenshots_of_the_steps_before_them()
    {
        var guide = ImportedGuide.Assemble(
        [
            Picture(1, 100),
            Block(ImportBlockKind.Heading, "Order a laptop"),
            Block(ImportBlockKind.Text, "How to order a laptop."),
            Block(ImportBlockKind.Step, "Click \"Order\""),
            Picture(2, 500),
            Block(ImportBlockKind.Step, "Type \"Laptop\""),
            Block(ImportBlockKind.Heading, "Paying"),
            Block(ImportBlockKind.Step, "Click \"Pay\""),
            Picture(3, 500),
            Picture(4, 500),
            Block(ImportBlockKind.Text, "Warning: payments cannot be undone."),
        ]);

        guide.Title.Should().Be("Order a laptop");
        guide.Description.Select(p => p.Text).Should().Equal("How to order a laptop.");
        guide.StepCount.Should().Be(3);
        guide.Rows.Select(r => (r.Kind, r.Text.Text, r.Image?.Data?[0], r.CalloutStyle)).Should().Equal(
            (StepKind.Step, "Click \"Order\"", (byte)2, null),
            (StepKind.Step, "Type \"Laptop\"", null, null),
            (StepKind.Section, "Paying", null, null),
            (StepKind.Step, "Click \"Pay\"", (byte)3, null),
            (StepKind.Callout, "Warning: payments cannot be undone.", null, CalloutStyle.Warning));
    }

    [Fact]
    public void A_picture_much_narrower_than_the_widest_is_not_a_screenshot_and_one_of_unknown_width_is()
    {
        var guide = ImportedGuide.Assemble(
        [
            Block(ImportBlockKind.Step, "Click \"Save\""),
            Picture(1, 120),
            Picture(2, 500),
            Block(ImportBlockKind.Step, "Click \"Close\""),
            Picture(3, 0),
        ]);

        guide.Rows.Select(r => r.Image?.Data?[0]).Should().Equal((byte)2, (byte)3);
    }

    [Fact]
    public void Empty_text_is_dropped_and_white_space_tidied()
    {
        var guide = ImportedGuide.Assemble(
        [
            Block(ImportBlockKind.Title, "  Order \n a   laptop "),
            Block(ImportBlockKind.Text, "   "),
            new ImportBlock(ImportBlockKind.Step, new ImportedParagraph([new ImportedRun("  Go to "), new ImportedRun("the  shop", "https://shop.example"), new ImportedRun(" ")])),
        ]);

        guide.Title.Should().Be("Order a laptop");
        guide.Description.Should().BeEmpty();
        guide.Rows.Should().ContainSingle().Which.Text.Runs.Should().Equal(new ImportedRun("Go to "), new ImportedRun("the shop", "https://shop.example"));
    }

    [Theory]
    [InlineData("Tip: use Ctrl+S", CalloutStyle.Tip)]
    [InlineData("Hint - search first", CalloutStyle.Tip)]
    [InlineData("ALERT! This deletes the report", CalloutStyle.Warning)]
    [InlineData("Important: check the totals", CalloutStyle.Warning)]
    [InlineData("Danger: cannot be undone", CalloutStyle.Danger)]
    [InlineData("Tipping is optional", CalloutStyle.Note)]
    [InlineData("Remember the date", CalloutStyle.Note)]
    public void A_callout_looks_as_its_first_word_says(string text, CalloutStyle style) =>
        ImportedGuide.CalloutOf(text).Should().Be(style);

    [Fact]
    public void Text_becomes_encoded_paragraphs_with_links_kept_and_written_addresses_linked()
    {
        var html = ImportedText.ToHtml(
        [
            new ImportedParagraph("Navigate to https://go.example.com/app/!Sp-BG/homepage."),
            new ImportedParagraph([new ImportedRun("Open "), new ImportedRun("the <report>", "https://example.com/r?a=1&b=2"), new ImportedRun(" & "), new ImportedRun("this", "javascript:alert(1)")]),
            new ImportedParagraph(" "),
        ]);

        html.Should().Be(
            "<p>Navigate to <a href=\"https://go.example.com/app/!Sp-BG/homepage\">https://go.example.com/app/!Sp-BG/homepage</a>.</p>"
            + "<p>Open <a href=\"https://example.com/r?a=1&amp;b=2\">the &lt;report&gt;</a> &amp; this</p>");
    }

    [Theory]
    [InlineData("Click \"Ben's Test Company\"", StepActionType.Click, null)]
    [InlineData("Double-click the file", StepActionType.Click, null)]
    [InlineData("Type \"Billable Expenses - Outstanding\"", StepActionType.Type, null)]
    [InlineData("Navigate to https://go.xero.com/app/!Sp-BG/homepage", StepActionType.Navigate, "https://go.xero.com/app/!Sp-BG/homepage")]
    [InlineData("Go to the settings", StepActionType.Navigate, null)]
    [InlineData("Open the Reports menu", StepActionType.Manual, null)]
    [InlineData("Open https://example.com/reports.", StepActionType.Navigate, "https://example.com/reports")]
    [InlineData("Select \"GST\" from the list", StepActionType.Select, null)]
    [InlineData("Press Ctrl+S", StepActionType.KeyPress, null)]
    [InlineData("Klicken Sie auf \"Speichern\"", StepActionType.Manual, null)]
    [InlineData("Clicked items are blue", StepActionType.Manual, null)]
    public void A_steps_action_comes_from_its_verb(string text, StepActionType action, string? pageUrl) =>
        ImportedText.ActionOf(new ImportedParagraph(text)).Should().Be(new ImportedAction(action, pageUrl));

    [Fact]
    public void A_navigate_steps_page_is_its_links_address()
    {
        var text = new ImportedParagraph([new ImportedRun("Navigate to "), new ImportedRun("the homepage", "https://go.example.com/home")]);

        ImportedText.ActionOf(text).Should().Be(new ImportedAction(StepActionType.Navigate, "https://go.example.com/home"));
    }

    [Fact]
    public void The_source_domain_is_the_host_of_the_first_address()
    {
        ImportedText.SourceDomainOf([null, "https://Go.Example.com/app", "https://other.example"]).Should().Be("go.example.com");
        ImportedText.SourceDomainOf([null]).Should().BeNull();
    }

    [Theory]
    [InlineData("https://example.com/a", "https://example.com/a")]
    [InlineData(" http://example.com ", "http://example.com")]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("file:///etc/passwd", null)]
    [InlineData("/relative", null)]
    [InlineData("mailto:someone@example.com", null)]
    public void Only_web_addresses_are_kept(string href, string? expected) => ImportedText.WebAddress(href).Should().Be(expected);

    private static ImportBlock Block(ImportBlockKind kind, string text) => ImportBlock.Of(kind, new ImportedParagraph(text));

    private static ImportBlock Picture(byte id, double width) => ImportBlock.Picture(new ImportedImage([id], width));
}
