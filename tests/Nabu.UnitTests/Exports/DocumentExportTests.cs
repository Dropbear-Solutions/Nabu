using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Exports;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Nabu.UnitTests.Exports;

/// <summary>
/// EXP-03 and EXP-04 (ADR 0061): the HTML and Word exports, and BRD-02: how a workspace's logo, colour and footer text
/// brand them and the PDF's print view.
/// </summary>
public sealed partial class DocumentExportTests : IDisposable
{
    private static readonly Microsoft.Extensions.Localization.IStringLocalizer English = new Nabu.Infrastructure.Localization.NeutralStringLocalizer();

    private static readonly ExportBranding Contoso = new("Contoso & Co", new ExportImage(ExportBranding.LogoFileName, 300, 100), "#ffc107", "Contoso & Co. For internal use only.");

    private readonly DirectoryInfo _images = Directory.CreateTempSubdirectory("nabu-document-test-");
    private readonly byte[] _screenshot = Bytes(200_003, 1);
    private readonly byte[] _logo = Bytes(5_000, 2);

    public DocumentExportTests()
    {
        File.WriteAllBytes(Path.Combine(_images.FullName, "step-001.png"), _screenshot);
        File.WriteAllBytes(Path.Combine(_images.FullName, "step-002.png"), _screenshot);
        File.WriteAllBytes(Path.Combine(_images.FullName, ExportBranding.LogoFileName), _logo);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _images.Delete(recursive: true);

    [Fact]
    public async Task Html_export_is_one_file_that_holds_its_images_and_loads_nothing()
    {
        var html = await HtmlAsync(Guide() with { Branding = Contoso });

        html.Should().StartWith("<!doctype html>")
            .And.Contain("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'\">")
            .And.Contain("<meta name=\"viewport\"")
            .And.Contain("<title>Order a laptop</title>")
            .And.Contain($"<img class=\"logo\" src=\"data:image/png;base64,{System.Convert.ToBase64String(_logo)}\" width=\"300\" height=\"100\" alt=\"Contoso &amp; Co\">")
            .And.Contain($"<img src=\"data:image/png;base64,{System.Convert.ToBase64String(_screenshot)}\" width=\"640\" height=\"400\" alt=\"Screenshot of step 1: Click Order\">")
            .And.Contain("<footer class=\"brand-footer\"><p>Contoso &amp; Co. For internal use only.</p></footer>\n</body>")
            .And.NotContain("nabu-image-")
            .And.NotContain("<script")
            .And.NotContain("images/step-001.png", "every image is in the file");
        ImageSources().Matches(html).Select(m => m.Groups[1].Value).Should().OnlyContain(s => s.StartsWith("data:image/png;base64,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Html_export_of_a_guide_without_branding_has_nabus_colour_and_no_footer()
    {
        var html = await HtmlAsync(Guide());

        html.Should().Contain(":root { --accent: #0d6efd; --on-accent: #ffffff; }")
            .And.NotContain("class=\"logo\"")
            .And.NotContain("<footer");
        Encoding.UTF8.GetPreamble().Should().NotBeEmpty();
        html.Should().NotStartWith("﻿", "no byte-order mark");
    }

    [Fact]
    public async Task Html_export_holds_a_webp_screenshot_as_webp()
    {
        File.Copy(Path.Combine(_images.FullName, "step-001.png"), Path.Combine(_images.FullName, "step-001.webp"));
        var guide = Guide();
        var html = await HtmlAsync(guide with { Steps = [guide.Steps[0] with { Image = new ExportImage("step-001.webp", 640, 400) }] });

        html.Should().Contain($"<img src=\"data:image/webp;base64,{System.Convert.ToBase64String(_screenshot)}\"");
    }

    [Theory]
    [InlineData(ExportFormat.Pdf, true)]
    [InlineData(ExportFormat.Word, true)]
    [InlineData(ExportFormat.Html, true)]
    [InlineData(ExportFormat.Markdown, false)]
    [InlineData(ExportFormat.Native, false)]
    public void Only_the_documents_people_read_are_branded(ExportFormat format, bool branded) =>
        ExportBranding.AppliesTo(format).Should().Be(branded);

    [Fact]
    public void An_images_media_type_follows_its_file_name()
    {
        new ExportImage(ExportImage.FileNameFor(7), 1, 1).Should().Match<ExportImage>(i => i.FileName == "step-007.png" && i.ContentType == "image/png");
        new ExportImage(ExportImage.FileNameFor(12, ExportImage.WebPExtension), 1, 1).Should().Match<ExportImage>(i => i.FileName == "step-012.webp" && i.ContentType == "image/webp");
    }

    [Fact]
    public void The_print_view_carries_the_logo_and_colour_and_its_pages_the_footer_text()
    {
        var html = GuidePrintView.Render(Guide() with { Branding = Contoso }, "https://export.nabu.invalid", English);

        html.Should().Contain(":root { --accent: #ffc107; --on-accent: #000000; }", "dark digits read better on amber")
            .And.Contain("<header>\n<img class=\"logo\" src=\"images/logo.png\" width=\"300\" height=\"100\" alt=\"Contoso &amp; Co\">\n<h1>Order a laptop</h1>")
            .And.Contain("background: var(--accent); color: var(--on-accent);")
            .And.NotContain("<footer", "the footer text is printed on every page instead");
        GuidePrintView.Footer("Order <a> laptop", Contoso.Footer).Should()
            .Contain("Contoso &amp; Co. For internal use only.")
            .And.Contain("Order &lt;a&gt; laptop")
            .And.Contain("class=\"pageNumber\"");
        GuidePrintView.Footer("Order a laptop").Should().NotContain("Contoso");
    }

    [Fact]
    public void EDT07_the_print_view_shows_a_callout_in_a_steps_text_as_a_box_that_starts_with_its_label()
    {
        var guide = Guide();
        var step = guide.Steps[0] with { InstructionHtml = "<p>Click Order.</p><div class=\"nabu-callout\" data-callout=\"tip\"><p>It is free.</p></div>" };

        var html = GuidePrintView.Render(guide with { Steps = [step] }, "https://export.nabu.invalid", English);

        html.Should().Contain("<div class=\"text\"><p>Click Order.</p><div class=\"callout callout-tip\" role=\"note\"><div class=\"callout-label\">Tip</div><p>It is free.</p></div></div>");
    }

    [Theory]
    [InlineData("red; } body { display: none")]
    [InlineData("#fff\"></style><script>alert(1)</script>")]
    [InlineData("#12")]
    public void A_colour_that_is_not_one_is_never_written_into_a_page(string stored)
    {
        var html = GuidePrintView.Render(Guide() with { Branding = Contoso with { Colour = stored } }, "https://export.nabu.invalid", English);

        html.Should().Contain(":root { --accent: #0d6efd;").And.NotContain(stored);
    }

    [Fact]
    public async Task Word_export_is_a_valid_document_with_the_guide_in_order()
    {
        using var culture = Nabu.Infrastructure.Localization.CultureScope.For("en-GB");
        using var word = await WordAsync(Full() with { Branding = Contoso });

        var errors = new OpenXmlValidator(FileFormatVersions.Office2019).Validate(word, Ct).Select(e => $"{e.Path?.XPath}: {e.Description}").ToList();
        errors.Should().BeEmpty();

        var body = word.MainDocumentPart!.Document!.Body!;
        Describe(body).Should().Equal(
            "picture: Contoso & Co",
            "Title: Order a laptop",
            "NabuDetails: 3 steps · by Ada _Admin_ · updated 5 Dec 2026 · recorded on shop.example.com",
            "Before you start: ask your manager.",
            "step: Click Order",
            "NabuPicture: picture: Screenshot of step 1: Click Order",
            "Heading1: Checkout #1 <now>",
            "table: NabuCalloutWarning: Warning | NabuCalloutWarning: Orders over £2,000 need approval. / NabuCalloutWarning: Ask first.",
            string.Empty,
            "step: Wait for the email.",
            "Heading1: Payment",
            "step: Pay.",
            "NabuPicture: picture: Screenshot of step 3: Pay.");
        body.Descendants<Paragraph>().Single(p => Text(p) == "Warning").Descendants<Bold>().Should().NotBeEmpty("a callout starts with its label in bold");
        word.PackageProperties.Title.Should().Be("Order a laptop");
        word.PackageProperties.Creator.Should().Be("Ada _Admin_");
    }

    [Fact]
    public async Task Word_steps_are_one_numbered_list_with_the_text_kept_on_the_page_of_its_screenshot()
    {
        using var word = await WordAsync(Full() with { Branding = Contoso });

        var paragraphs = word.MainDocumentPart!.Document!.Body!.Elements<Paragraph>().ToList();
        var numbered = paragraphs.Where(p => p.ParagraphProperties?.NumberingProperties?.NumberingId?.Val?.Value == WordNumbering.StepsId).ToList();
        numbered.Select(Text).Should().Equal("Click Order", "Wait for the email.", "Pay.");
        numbered.Should().OnlyContain(p => p.ParagraphProperties!.NumberingProperties!.NumberingLevelReference!.Val!.Value == 0);
        numbered[0].ParagraphProperties!.KeepNext.Should().NotBeNull("the text stays with its screenshot");
        numbered[1].ParagraphProperties!.KeepNext.Should().BeNull("a step without a screenshot keeps with nothing");

        var level = word.MainDocumentPart.NumberingDefinitionsPart!.Numbering!.Elements<AbstractNum>().First().Elements<Level>().Single();
        level.LevelText!.Val!.Value.Should().Be("%1.");
        level.NumberingSymbolRunProperties!.GetFirstChild<Color>()!.Val!.Value.Should().Be(
            Nabu.Core.Workspaces.Branding.Hex(Contoso.AccentText), "amber is darkened until the numbers read on white");
        Nabu.Core.Workspaces.Branding.Contrast(Contoso.AccentText, "#ffffff").Should().BeGreaterThanOrEqualTo(4.5);

        var title = word.MainDocumentPart.StyleDefinitionsPart!.Styles!.Elements<Style>().Single(s => s.StyleId == WordStyles.Title);
        title.StyleParagraphProperties!.ParagraphBorders!.BottomBorder!.Color!.Value.Should().Be("FFC107", "the rule under the title is the brand colour");
    }

    [Fact]
    public async Task Word_pictures_are_the_files_themselves_described_and_fitted_to_the_page()
    {
        var guide = Full() with { Branding = Contoso };
        using var word = await WordAsync(guide);

        var main = word.MainDocumentPart!;
        var drawings = main.Document!.Body!.Descendants<Drawing>().ToList();
        drawings.Should().HaveCount(3);
        drawings.Select(d => d.Descendants<DW.DocProperties>().Single().Description!.Value).Should().Equal("Contoso & Co", "Screenshot of step 1: Click Order", "Screenshot of step 3: Pay.");
        drawings.Select(d => d.Descendants<DW.DocProperties>().Single().Id!.Value).Should().OnlyHaveUniqueItems();
        foreach (var (drawing, expected) in drawings.Zip(new[] { _logo, _screenshot, _screenshot }))
        {
            var id = drawing.Descendants<DocumentFormat.OpenXml.Drawing.Blip>().Single().Embed!.Value!;
            await using var stream = main.GetPartById(id).GetStream();
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, Ct);
            copy.ToArray().Should().Equal(expected);
        }

        // At 96 dots to the inch 640 pixels are wider than the page beside the step's indent, so they take its width.
        var screenshot = drawings[1].Descendants<DW.Extent>().Single();
        screenshot.Cx!.Value.Should().Be((11906 - (2 * 1134) - 567) * 635L);
        ((double)screenshot.Cx.Value / screenshot.Cy!.Value).Should().BeApproximately(640.0 / 400, 0.001);

        // The logo is at most 60 × 15 mm.
        var logo = drawings[0].Descendants<DW.Extent>().Single();
        logo.Cy!.Value.Should().BeLessThanOrEqualTo(15 * 36_000);
        ((double)logo.Cx!.Value / logo.Cy!.Value).Should().BeApproximately(3.0, 0.01);
    }

    [Theory]
    [InlineData(4000, 1000)]
    [InlineData(1000, 5000)]
    public async Task Word_pictures_larger_than_the_page_are_made_smaller_in_proportion(int width, int height)
    {
        var guide = Guide();
        guide = guide with { Steps = [guide.Steps[0] with { Image = new ExportImage("step-001.png", width, height) }] };
        using var word = await WordAsync(guide);

        var extent = word.MainDocumentPart!.Document!.Body!.Descendants<DW.Extent>().Single();
        extent.Cx!.Value.Should().BeLessThanOrEqualTo((11906 - (2 * 1134) - 567) * 635L);
        extent.Cy!.Value.Should().BeLessThanOrEqualTo(190 * 36_000L);
        ((double)extent.Cx.Value / extent.Cy.Value).Should().BeApproximately((double)width / height, 0.01);
    }

    [Fact]
    public async Task Word_footer_has_the_footer_text_the_title_and_page_numbers()
    {
        using var word = await WordAsync(Guide() with { Branding = Contoso });

        var footer = word.MainDocumentPart!.FooterParts.Single().Footer!;
        var paragraphs = footer.Elements<Paragraph>().ToList();
        Text(paragraphs[0]).Should().Be("Contoso & Co. For internal use only.");
        Text(paragraphs[1]).Should().StartWith("Order a laptop");
        footer.Descendants<SimpleField>().Select(f => f.Instruction!.Value!.Trim()).Should().Equal("PAGE", "NUMPAGES");
        var section = word.MainDocumentPart.Document!.Body!.Elements().Last().Should().BeOfType<SectionProperties>().Subject;
        section.GetFirstChild<FooterReference>()!.Id!.Value.Should().Be(word.MainDocumentPart.GetIdOfPart(word.MainDocumentPart.FooterParts.Single()));
    }

    [Fact]
    public async Task BRD04_exports_say_made_with_nabu_at_their_foot_only_when_the_workspace_says_so_ADR_0080()
    {
        var credited = Guide() with { Branding = Contoso with { Credit = true } };

        // HTML: after the footer text, at the end of the page.
        (await HtmlAsync(credited)).Should().Contain("<footer class=\"brand-footer\"><p>Contoso &amp; Co. For internal use only.</p><p class=\"nabu-credit\">Made with Nabu</p></footer>\n</body>");
        (await HtmlAsync(Guide() with { Branding = ExportBranding.None with { Credit = true } })).Should().Contain("<footer class=\"brand-footer\"><p class=\"nabu-credit\">Made with Nabu</p></footer>");
        (await HtmlAsync(Guide() with { Branding = Contoso })).Should().NotContain("Made with Nabu");

        // PDF: in every page's footer, between the title and the page number.
        GuidePrintView.Render(credited, "https://export.nabu.invalid", English).Should().NotContain("Made with Nabu", "it is printed in the page footer");
        var footer = GuidePrintView.Footer("Order a laptop", Contoso.Footer, "Made with Nabu");
        footer.IndexOf("Order a laptop", StringComparison.Ordinal).Should().BeLessThan(footer.IndexOf("Made with Nabu", StringComparison.Ordinal));
        footer.IndexOf("Made with Nabu", StringComparison.Ordinal).Should().BeLessThan(footer.IndexOf("pageNumber", StringComparison.Ordinal));
        GuidePrintView.Footer("Order a laptop", Contoso.Footer).Should().NotContain("Made with Nabu");

        // Word: its own line under the title and page numbers.
        using (var word = await WordAsync(credited))
        {
            var paragraphs = word.MainDocumentPart!.FooterParts.Single().Footer!.Elements<Paragraph>().ToList();
            paragraphs.Select(p => Text(p)).Should().HaveCount(3).And.EndWith("Made with Nabu");
            paragraphs[2].ParagraphProperties!.Justification!.Val!.Value.Should().Be(JustificationValues.Center);
        }

        using (var word = await WordAsync(Guide() with { Branding = Contoso }))
        {
            word.MainDocumentPart!.FooterParts.Single().Footer!.InnerText.Should().NotContain("Made with Nabu");
        }
    }

    [Fact]
    public async Task Word_export_without_branding_has_no_logo_and_a_footer_of_title_and_pages()
    {
        using var word = await WordAsync(Guide());

        var main = word.MainDocumentPart!;
        main.Document!.Body!.Elements<Paragraph>().First().Descendants<Drawing>().Should().BeEmpty();
        main.FooterParts.Single().Footer!.Elements<Paragraph>().Should().ContainSingle();
        main.StyleDefinitionsPart!.Styles!.Elements<Style>().Single(s => s.StyleId == WordStyles.Title)
            .StyleParagraphProperties!.ParagraphBorders!.BottomBorder!.Color!.Value.Should().Be("0D6EFD");
    }

    [Fact]
    public void Rich_text_keeps_its_formatting_and_collapses_whitespace_as_a_browser_does()
    {
        var (paragraphs, _) = Convert("<p>  Click   <strong>New</strong>\n<em>expense</em> <u>now</u>, <s>later</s> and <code>x  =  1</code>  </p>");

        paragraphs.Should().ContainSingle();
        Text(paragraphs[0]).Should().Be("Click New expense now, later and x = 1");
        var runs = paragraphs[0].Elements<Run>().ToList();
        runs.Single(r => r.InnerText == "New").RunProperties!.Bold.Should().NotBeNull();
        runs.Single(r => r.InnerText == "expense").RunProperties!.Italic.Should().NotBeNull();
        runs.Single(r => r.InnerText == "now").RunProperties!.Underline!.Val!.Value.Should().Be(UnderlineValues.Single);
        runs.Single(r => r.InnerText == "later").RunProperties!.Strike.Should().NotBeNull();
        runs.Single(r => r.InnerText == "x = 1").RunProperties!.RunStyle!.Val!.Value.Should().Be(WordStyles.Code);
    }

    [Fact]
    public void Only_web_and_mail_links_become_hyperlinks()
    {
        var (paragraphs, main) = Convert("<p>See <a href=\"https://example.com/a?b=1&amp;c=2\">the <strong>site</strong></a>, <a href=\"mailto:help@example.com\"></a> or <a href=\"javascript:alert(1)\">this</a>.</p>");

        Text(paragraphs[0]).Should().Be("See the site, mailto:help@example.com or this.");
        var links = paragraphs[0].Elements<Hyperlink>().ToList();
        links.Should().HaveCount(2);
        links[0].InnerText.Should().Be("the site");
        links[0].Descendants<RunStyle>().Should().OnlyContain(s => s.Val!.Value == WordStyles.Hyperlink);
        main.HyperlinkRelationships.Single(r => r.Id == links[0].Id).Uri.Should().Be(new Uri("https://example.com/a?b=1&c=2"));
        links[1].InnerText.Should().Be("mailto:help@example.com", "a link with no words reads as its address");
        main.HyperlinkRelationships.Should().HaveCount(2, "javascript: is not a link");
    }

    [Fact]
    public void Lists_use_words_numbering_and_each_numbered_list_starts_at_one()
    {
        var (paragraphs, main) = Convert("<ul><li>One</li><li>Two<ul><li>Two A</li></ul></li></ul><ol><li>First</li><li>Second</li></ol><p>Then</p><ol><li>Again</li></ol>");

        string Describe(Paragraph p)
        {
            var numbering = p.ParagraphProperties?.NumberingProperties;
            return numbering is null ? Text(p) : $"{Text(p)} ({numbering.NumberingId!.Val!.Value}, level {numbering.NumberingLevelReference!.Val!.Value})";
        }

        paragraphs.Select(Describe).Should().Equal("One (2, level 0)", "Two (2, level 0)", "Two A (2, level 1)", "First (3, level 0)", "Second (3, level 0)", "Then", "Again (4, level 0)");
        var instances = main.NumberingDefinitionsPart!.Numbering!.Elements<NumberingInstance>().ToList();
        instances.Where(n => n.NumberID!.Value >= 3).Should().OnlyContain(n => n.Descendants<StartOverrideNumberingValue>().Single().Val!.Value == 1);
        paragraphs[2].ParagraphProperties!.Indentation!.Left!.Value.Should().Be("720");
        paragraphs[2].ParagraphProperties!.Indentation!.Hanging!.Value.Should().Be("360");
    }

    [Fact]
    public async Task EXP04_a_callout_is_a_shaded_table_whose_header_row_is_its_label()
    {
        using var word = await WordAsync(Full());

        var table = word.MainDocumentPart!.Document!.Body!.Elements<Table>().Single();
        var rows = table.Elements<TableRow>().ToList();
        rows.Should().HaveCount(2);
        rows[0].TableRowProperties!.GetFirstChild<TableHeader>().Should().NotBeNull("Word's accessibility checker and screen readers find the label as the table's header");
        rows[1].TableRowProperties.Should().BeNull("only the label is a header");
        table.Elements<TableGrid>().Single().Elements<GridColumn>().Should().ContainSingle("a callout is one column");
        table.Descendants<TableCellProperties>().Should().OnlyContain(c => c.Shading!.Fill!.Value == "FFF3CD", "a warning is shaded light amber");
        table.GetFirstChild<TableProperties>()!.TableBorders!.InsideHorizontalBorder!.Val!.Value.Should().Be(BorderValues.Nil, "the label and the text share one box");
        table.GetFirstChild<TableProperties>()!.GetFirstChild<TableCaption>()!.Val!.Value.Should().Be("Warning");
        table.NextSibling().Should().BeOfType<Paragraph>("Word joins tables that touch");
    }

    [Theory]
    [InlineData(CalloutStyle.Tip)]
    [InlineData(CalloutStyle.Note)]
    [InlineData(CalloutStyle.Warning)]
    [InlineData(CalloutStyle.Danger)]
    public void EXP04_callout_colours_print_light_and_keep_text_and_links_readable(CalloutStyle style)
    {
        var (fill, _, text) = WordStyles.CalloutColours(style);

        Nabu.Core.Workspaces.Branding.Contrast("#" + text, "#" + fill).Should().BeGreaterThanOrEqualTo(4.5, "WCAG AA");
        Nabu.Core.Workspaces.Branding.Contrast("#" + WordStyles.LinkColour, "#" + fill).Should().BeGreaterThanOrEqualTo(4.5, "links in a callout read too");
        Nabu.Core.Workspaces.Branding.Contrast("#" + fill, "#ffffff").Should().BeLessThan(1.4, "the shading is a light tint, which prints light");
    }

    [Fact]
    public async Task EDT07_a_callout_in_a_steps_text_is_a_table_under_the_steps_number()
    {
        var guide = Guide();
        var html = "<p>Open <strong>Settings</strong>.</p><div class=\"nabu-callout\" data-callout=\"danger\"><p>Do not close it.</p><ul><li>Ever</li></ul></div><p>Then save.</p>";
        using var word = await WordAsync(guide with
        {
            Steps = [guide.Steps[0] with { InstructionHtml = html }, new ExportStep(Guid.CreateVersion7(), 2, StepActionType.Manual, "<div class=\"nabu-callout\" data-callout=\"tip\"><p>Only a tip.</p></div>", "Only a tip.", null, null, null, null)],
        });

        new OpenXmlValidator(FileFormatVersions.Office2019).Validate(word, Ct).Select(e => $"{e.Path?.XPath}: {e.Description}").Should().BeEmpty();
        Describe(word.MainDocumentPart!.Document!.Body!).Skip(3).Should().Equal(
            "step: Open Settings.",
            "table: NabuCalloutDanger: Danger | NabuCalloutDanger: Do not close it. / list: Ever",
            string.Empty,
            "Then save.",
            "NabuPicture: picture: Screenshot of step 1: Click Order",
            "step: ",
            "table: NabuCalloutTip: Tip | NabuCalloutTip: Only a tip.",
            string.Empty);
        var tables = word.MainDocumentPart.Document.Body!.Elements<Table>().ToList();
        tables.Should().OnlyContain(t => t.GetFirstChild<TableProperties>()!.TableIndentation!.Width!.Value == 567, "a step's callouts are indented under its number");
        tables[0].Descendants<Paragraph>().Should().OnlyContain(p => p.ParagraphProperties!.KeepNext != null, "the step is kept on the page of its screenshot");
    }

    [Fact]
    public void Code_blocks_keep_their_lines_spaces_and_tabs()
    {
        var (paragraphs, _) = Convert("<pre>if (x)\n    y();\tdone\n</pre>");

        paragraphs.Should().ContainSingle();
        paragraphs[0].ParagraphProperties!.ParagraphStyleId!.Val!.Value.Should().Be(WordStyles.CodeBlock);
        paragraphs[0].Descendants<Break>().Should().ContainSingle();
        paragraphs[0].Descendants<TabChar>().Should().ContainSingle();
        paragraphs[0].Descendants<Text>().Select(t => t.Text).Should().Equal("if (x)", "    y();", "done");
        paragraphs[0].Descendants<Text>().Should().OnlyContain(t => t.Space!.Value == SpaceProcessingModeValues.Preserve);
    }

    [Fact]
    public void Line_breaks_blank_lines_quotes_and_odd_characters()
    {
        var (paragraphs, _) = Convert("<p>a<br>b<br></p><p><br></p><p></p><blockquote><p>Quoted</p></blockquote><p>Bell\u0007 and 😀 and \uD800 lone</p>");

        paragraphs.Should().HaveCount(4);
        paragraphs[0].Descendants<Break>().Should().ContainSingle("a line break that ends a paragraph is not shown");
        Text(paragraphs[0]).Should().Be("ab");
        paragraphs[1].Elements<Run>().Should().BeEmpty("a paragraph that was a line break is an empty line");
        paragraphs[2].ParagraphProperties!.ParagraphStyleId!.Val!.Value.Should().Be(WordStyles.Quote);
        Text(paragraphs[3]).Should().StartWith("Bell and 😀 and ").And.EndWith(" lone");
        WordText.Clean("Bell\u0007, \uD83D\uDE00, lone \uD800 and \uDC00 halves, tab\tand line\n").Should().Be("Bell, \uD83D\uDE00, lone  and  halves, tab\tand line\n");
        WordText.Clean("plain").Should().BeSameAs("plain");
    }

    /// <summary>The body's paragraphs, and each table as its rows (separated by "|") of paragraphs (by "/").</summary>
    private static List<string> Describe(Body body) =>
    [
        .. body.ChildElements.Where(e => e is Paragraph or Table).Select(e => e is Table table
            ? "table: " + string.Join(" | ", table.Elements<TableRow>().Select(row => string.Join(" / ", row.Descendants<Paragraph>().Select(DescribeParagraph))))
            : DescribeParagraph((Paragraph)e)),
    ];

    private static string DescribeParagraph(Paragraph p)
    {
        var style = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        var numbered = p.ParagraphProperties?.NumberingProperties?.NumberingId?.Val?.Value;
        var picture = p.Descendants<DW.DocProperties>().SingleOrDefault()?.Description?.Value;
        var content = picture is null ? Text(p) : "picture: " + picture;
        return numbered == WordNumbering.StepsId ? "step: " + content : numbered is not null ? "list: " + content : style is null ? content : style + ": " + content;
    }

    private static string Text(Paragraph paragraph) => string.Concat(paragraph.Descendants<Text>().Select(t => t.Text));

    private static (List<Paragraph> Paragraphs, MainDocumentPart Main) Convert(string html, WordBlock block = default)
    {
        var document = WordprocessingDocument.Create(new MemoryStream(), WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        var numbering = new WordNumbering("0D6EFD", 567);
        main.AddNewPart<NumberingDefinitionsPart>().Numbering = numbering.Element;
        return (new HtmlToWord(main, numbering).Convert(html, block), main);
    }

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static async Task<string> HtmlAsync(ExportDocument guide)
    {
        using var output = new MemoryStream();
        await new HtmlGuideExporter(English).WriteAsync(guide, output, ExportProgress.None, Ct);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static async Task<WordprocessingDocument> WordAsync(ExportDocument guide)
    {
        var output = new MemoryStream();
        await new WordGuideExporter(English).WriteAsync(guide, output, ExportProgress.None, Ct);
        output.Position = 0;
        return WordprocessingDocument.Open(output, isEditable: false);
    }

    /// <summary>Step 1 with a screenshot, the heading "Checkout #1 &lt;now&gt;", a warning, step 2, the heading "Payment", step 3 with a screenshot.</summary>
    private ExportDocument Full()
    {
        var guide = Guide();
        return guide with
        {
            Steps =
            [
                guide.Steps[0],
                new ExportStep(Guid.CreateVersion7(), null, StepActionType.Manual, "<p>Checkout #1 &lt;now&gt;</p>", "Checkout #1 <now>", null, null, null, null, StepKind.Section),
                new ExportStep(Guid.CreateVersion7(), null, StepActionType.Manual, "<p>Orders over <strong>£2,000</strong> need approval.</p><p>Ask first.</p>", "Orders over £2,000 need approval. Ask first.", null, null, null, null, StepKind.Callout, CalloutStyle.Warning),
                guide.Steps[1],
                new ExportStep(Guid.CreateVersion7(), null, StepActionType.Manual, "<p>Payment</p>", "Payment", null, null, null, null, StepKind.Section),
                new ExportStep(Guid.CreateVersion7(), 3, StepActionType.Manual, "<p>Pay.</p>", "Pay.", null, null, null, new ExportImage("step-002.png", 1280, 720)),
            ],
        };
    }

    private ExportDocument Guide() => new(
        Guid.CreateVersion7(),
        "Order a laptop",
        "<p>Before you start: <strong>ask</strong> your manager.</p>",
        "Before you start: ask your manager.",
        "Ada _Admin_",
        "shop.example.com",
        GuideStatus.Published,
        new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Unspecified),
        new DateTime(2026, 12, 5, 16, 30, 0, DateTimeKind.Unspecified),
        new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc),
        _images.FullName,
        [
            new ExportStep(Guid.CreateVersion7(), 1, StepActionType.Click, "<p>Click <strong>Order</strong></p>", "Click Order", "https://shop.example.com/", "Shop", "Dell XPS", new ExportImage("step-001.png", 640, 400)),
            new ExportStep(Guid.CreateVersion7(), 2, StepActionType.Manual, "<p>Wait for the email.</p>", "Wait for the email.", null, null, null, null),
        ]);

    [GeneratedRegex("<img[^>]* src=\"([^\"]*)\"")]
    private static partial Regex ImageSources();
}
