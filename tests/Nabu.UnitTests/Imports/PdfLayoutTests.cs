using Nabu.Core.Guides;
using Nabu.Core.Imports;

namespace Nabu.UnitTests.Imports;

/// <summary>
/// EXP-10 (ADR 0090): a guide's blocks from where the words and pictures of a PDF are, laid out as Scribe lays out its
/// PDF exports (A4, 595 by 842 points: the title at 20 points, the description at 12, each step's number at 14 and its
/// text at 11, a page number at 10 at the foot of each page).
/// </summary>
public sealed class PdfLayoutTests
{
    private const double PageWidth = 595;
    private const double PageHeight = 842;

    [Fact]
    public void A_scribe_page_gives_the_title_description_steps_and_screenshots_and_leaves_out_the_logo_and_page_number()
    {
        var page = Page(
            [
                .. Line("Exporting Outstanding Billable", 50, 57, 20),
                .. Line("Expenses Report in Xero", 50, 82, 20),
                .. Line("Learn how to generate and customize the Billable Expenses report in Xero to track", 56, 159, 12),
                .. Line("outstanding items.", 56, 175, 12),
                .. Step(1, "Navigate to https://go.example.com/app/homepage", 260),
                .. Step(2, "Click \"Reporting\"", 560),
                .. Line("1", 539, 807, 10),
            ],
            [Image(450, 40, 82, 1), Image(66, 294, 462, 2), Image(66, 590, 462, 3)]);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([page]));

        guide.Title.Should().Be("Exporting Outstanding Billable Expenses Report in Xero");
        guide.Description.Select(p => p.Text).Should().Equal("Learn how to generate and customize the Billable Expenses report in Xero to track outstanding items.");
        guide.Rows.Select(r => (r.Kind, r.Text.Text, r.Image?.Data?[0])).Should().Equal(
            (StepKind.Step, "Navigate to https://go.example.com/app/homepage", (byte)2),
            (StepKind.Step, "Click \"Reporting\"", (byte)3));
    }

    [Fact]
    public void A_logo_beside_a_title_that_wraps_does_not_split_it()
    {
        var page = Page([.. Line("Exporting Outstanding Billable", 50, 57, 20), .. Line("Expenses Report in Xero", 50, 82, 20), .. Step(1, "Click \"Save\"", 200)], [Image(450, 70, 82, 1)]);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([page]));

        guide.Title.Should().Be("Exporting Outstanding Billable Expenses Report in Xero");
        guide.Description.Should().BeEmpty();
    }

    [Fact]
    public void Steps_carry_on_across_pages_and_a_step_without_a_screenshot_keeps_none()
    {
        var first = Page([.. Line("Title", 50, 57, 20), .. Step(1, "Click \"Find a report\"", 70), .. Step(2, "Type \"Billable\"", 417), .. Line("1", 539, 807, 10)], [Image(66, 100, 462, 1)]);
        var second = Page([.. Step(3, "Click \"Billable\"", 70), .. Line("2", 539, 807, 10)], [Image(66, 100, 462, 3)]);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([first, second]));

        guide.Rows.Select(r => (r.Text.Text, r.Image?.Data?[0])).Should().Equal(
            ("Click \"Find a report\"", (byte)1),
            ("Type \"Billable\"", (byte?)null),
            ("Click \"Billable\"", (byte)3));
    }

    [Fact]
    public void A_page_number_that_is_the_next_step_number_is_not_a_step()
    {
        // Page 2 ends with step 1's screenshot, so its page number is the number the next step will have.
        var first = Page([.. Line("Title", 50, 57, 20), .. Step(1, "Click \"Save\"", 700), .. Line("1", 539, 807, 10)], []);
        var second = Page([.. Line("2", 539, 807, 10)], [Image(66, 70, 462, 1)]);
        var third = Page([.. Step(2, "Click \"Close\"", 70), .. Line("3", 539, 807, 10)], []);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([first, second, third]));

        guide.Rows.Select(r => (r.Kind, r.Text.Text, r.Image is not null)).Should().Equal(
            (StepKind.Step, "Click \"Save\"", true),
            (StepKind.Step, "Click \"Close\"", false));
    }

    [Fact]
    public void A_steps_text_that_wraps_is_one_step_and_text_below_it_in_larger_type_is_a_section()
    {
        var page = Page(
            [
                .. Line("Title", 50, 57, 20),
                .. Step(1, "Click the button that opens the report settings and then choose the", 100),
                .. Line("columns you want", 104, 116, 11),
                .. Line("Exporting", 66, 200, 16),
                .. Step(2, "Click \"Export\"", 240),
            ],
            []);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([page]));

        guide.Rows.Select(r => (r.Kind, r.Text.Text)).Should().Equal(
            (StepKind.Step, "Click the button that opens the report settings and then choose the columns you want"),
            (StepKind.Section, "Exporting"),
            (StepKind.Step, "Click \"Export\""));
    }

    [Fact]
    public void Text_between_steps_in_the_steps_size_is_a_callout_in_the_look_its_first_word_names()
    {
        var page = Page(
            [
                .. Line("Title", 50, 57, 20),
                .. Step(1, "Click \"Save\"", 100),
                .. Line("Tip: press Ctrl+S to save at any time.", 66, 160, 11),
                .. Line("Remember to check the totals.", 66, 220, 11),
            ],
            []);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([page]));

        guide.Rows.Select(r => (r.Kind, r.CalloutStyle, r.Text.Text)).Should().Equal(
            (StepKind.Step, (CalloutStyle?)null, "Click \"Save\""),
            (StepKind.Callout, CalloutStyle.Tip, "Tip: press Ctrl+S to save at any time."),
            (StepKind.Callout, CalloutStyle.Note, "Remember to check the totals."));
    }

    [Fact]
    public void A_step_number_alone_on_its_line_takes_the_text_beneath_it()
    {
        var page = Page(
            [
                .. Line("Title", 50, 57, 20),
                new LayoutWord("1", 75, 100, 83, 114, 14),
                .. Line("Click \"Reporting\"", 104, 118, 11),
            ],
            []);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([page]));

        guide.Rows.Select(r => r.Text.Text).Should().Equal("Click \"Reporting\"");
    }

    [Fact]
    public void Numbers_out_of_order_and_numbered_text_inside_a_step_do_not_start_steps()
    {
        var page = Page(
            [
                .. Line("Title", 50, 57, 20),
                .. Line("3 reasons to read this guide", 56, 80, 12),
                .. Step(1, "Click \"Settings\"", 100),
                .. Step(1, "Click \"Again\"", 140),
            ],
            []);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([page]));

        guide.Description.Select(p => p.Text).Should().Equal("3 reasons to read this guide");
        guide.Rows.Select(r => (r.Kind, r.Text.Text)).Should().Equal((StepKind.Step, "Click \"Settings\""), (StepKind.Callout, "1 Click \"Again\""));
    }

    [Fact]
    public void Words_in_a_link_keep_its_address_and_branding_lines_are_left_out()
    {
        var href = "https://go.example.com/app/homepage";
        var page = Page(
            [
                .. Line("Title", 50, 57, 20),
                new LayoutWord("1", 75, 100, 83, 112, 14),
                new LayoutWord("Navigate", 104, 101, 150, 111, 11),
                new LayoutWord("to", 153, 101, 163, 111, 11),
                new LayoutWord("the", 166, 101, 180, 111, 11, href),
                new LayoutWord("homepage", 183, 101, 230, 111, 11, href),
                .. Line("Made with Scribe - https://scribehow.com", 200, 790, 9),
            ],
            []);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([page]));

        guide.Rows.Should().ContainSingle().Which.Text.Runs.Should().Equal(new ImportedRun("Navigate to "), new ImportedRun("the homepage", href));
    }

    [Fact]
    public void Without_a_title_in_larger_type_the_text_before_the_steps_is_all_description()
    {
        var page = Page([.. Line("First paragraph.", 56, 60, 12), .. Line("Second paragraph.", 56, 120, 12), .. Step(1, "Click \"Save\"", 200)], []);

        var guide = ImportedGuide.Assemble(PdfLayout.Blocks([page]));

        guide.Title.Should().BeNull();
        guide.Description.Select(p => p.Text).Should().Equal("First paragraph.", "Second paragraph.");
    }

    /// <summary>Words of <paramref name="text"/> on one line from (<paramref name="left"/>, <paramref name="top"/>).</summary>
    private static IEnumerable<LayoutWord> Line(string text, double left, double top, double size)
    {
        var x = left;
        foreach (var word in text.Split(' '))
        {
            var width = word.Length * size * 0.5;
            yield return new LayoutWord(word, x, top, x + width, top + (size * 0.75), size);
            x += width + (size * 0.25);
        }
    }

    /// <summary>A step as Scribe draws it: its number in 14 points, its text in 11 beside it, on one line.</summary>
    private static IEnumerable<LayoutWord> Step(int number, string text, double top) =>
        [new LayoutWord(number.ToString(System.Globalization.CultureInfo.InvariantCulture), 75, top, 83, top + 10, 14), .. Line(text, 104, top + 1, 11)];

    /// <summary>A picture whose one byte of data says which it is.</summary>
    private static LayoutImage Image(double left, double top, double width, byte id) => new(left, top, left + width, top + (width * 0.56), [id]);

    private static LayoutPage Page(IEnumerable<LayoutWord> words, IReadOnlyList<LayoutImage> images) => new(PageWidth, PageHeight, [.. words], images);
}
