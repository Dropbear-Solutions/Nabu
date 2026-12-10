using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Exports;

namespace Nabu.UnitTests.Exports;

/// <summary>EXP-01, EXP-02 and EXP-09: what each export format writes for a guide, with GEN-06 section headings or without.</summary>
public sealed class ExportRenderingTests : IDisposable
{
    /// <summary>The neutral resources: the English text itself (L10N-01).</summary>
    private static readonly Microsoft.Extensions.Localization.IStringLocalizer English = new Nabu.Infrastructure.Localization.NeutralStringLocalizer();

    private static readonly DateTime Created = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Unspecified);
    private static readonly DateTime Updated = new(2026, 12, 5, 16, 30, 0, DateTimeKind.Unspecified);
    private static readonly DateTime Exported = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);

    private readonly DirectoryInfo _images = Directory.CreateTempSubdirectory("nabu-export-test-");

    public void Dispose() => _images.Delete(recursive: true);

    [Fact]
    public void Markdown_has_a_heading_details_and_a_section_per_step_with_its_image()
    {
        using var culture = Nabu.Infrastructure.Localization.CultureScope.For("en-GB");
        var markdown = MarkdownGuideExporter.Render(Guide("Order a *laptop* #2 <today>"), English);

        markdown.Should().Be(
            """
            # Order a \*laptop\* \#2 \<today>

            *2 steps · by Ada \_Admin\_ · updated 5 Dec 2026 · recorded on shop.example.com*

            Before you start: **ask** your manager.

            ## Step 1

            Click **Order**

            ![Screenshot of step 1: Click Order](images/step-001.png)

            ## Step 2

            Wait for the email.

            """.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public void Markdown_of_an_empty_guide_is_just_its_heading_and_details()
    {
        using var culture = Nabu.Infrastructure.Localization.CultureScope.For("en-GB");
        MarkdownGuideExporter.Render(Guide("Empty") with { Steps = [], DescriptionHtml = string.Empty, SourceDomain = null }, English)
            .Should().Be("# Empty\n\n*0 steps · by Ada \\_Admin\\_ · updated 5 Dec 2026*\n");
    }

    [Theory]
    [InlineData("en-GB", null, "updated 5 Dec 2026")]
    [InlineData("en-US", null, "updated Dec 5, 2026")]
    [InlineData("en-GB", "Pacific/Auckland", "updated 6 Dec 2026")]
    [InlineData("de-DE", "Pacific/Auckland", "updated 6. Dez. 2026")]
    [InlineData("en-US", "America/Los_Angeles", "updated Dec 5, 2026")]
    public void L10N06_the_details_give_the_day_in_the_requesters_time_zone_and_culture_ADR_0080(string culture, string? timeZone, string expected)
    {
        using var scope = Nabu.Infrastructure.Localization.CultureScope.For(culture);
        var guide = Guide("Dated") with { TimeZone = timeZone };

        MarkdownGuideExporter.Render(guide, English).Should().Contain(expected + " · recorded on shop.example.com");
        GuidePrintView.Render(guide, "https://export.nabu.invalid", English).Should().Contain(expected + " · recorded on shop.example.com");
    }

    [Fact]
    public void The_guide_file_is_versioned_json_with_utc_times_and_no_nulls()
    {
        var json = NativeGuideExporter.Serialize(Guide("Order a laptop"));

        var root = JsonDocument.Parse(json).RootElement;
        root.GetProperty("format").GetString().Should().Be("nabu.guide");
        root.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        root.GetProperty("generator").GetString().Should().MatchRegex(@"^Nabu \d+\.\d+\.\d+");
        root.GetProperty("exportedUtc").GetString().Should().Be("2026-12-06T08:00:00Z");
        var guide = root.GetProperty("guide");
        guide.GetProperty("status").GetString().Should().Be("published");
        guide.GetProperty("owner").GetString().Should().Be("Ada _Admin_");
        guide.GetProperty("createdUtc").GetString().Should().Be("2026-11-30T09:00:00Z");
        guide.GetProperty("updatedUtc").GetString().Should().Be("2026-12-05T16:30:00Z");
        var steps = guide.GetProperty("steps").EnumerateArray().ToList();
        steps[0].GetProperty("action").GetString().Should().Be("click");
        steps[0].GetProperty("typedValue").GetString().Should().Be("Dell XPS");
        steps[0].GetProperty("image").GetProperty("path").GetString().Should().Be("images/step-001.png");
        steps[1].GetProperty("action").GetString().Should().Be("manual");
        steps[1].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("id", "number", "action", "instructionHtml", "instructionText");
        json.Should().EndWith("}\n");
    }

    [Fact]
    public void Markdown_puts_steps_under_their_section_headings_numbered_straight_through()
    {
        using var culture = Nabu.Infrastructure.Localization.CultureScope.For("en-GB");
        var markdown = MarkdownGuideExporter.Render(Sectioned(), English);

        markdown.Should().Be(
            """
            # Order a laptop

            *3 steps · by Ada \_Admin\_ · updated 5 Dec 2026 · recorded on shop.example.com*

            Before you start: **ask** your manager.

            ## Step 1

            Click **Order**

            ![Screenshot of step 1: Click Order](images/step-001.png)

            ## Checkout \#1 \<now>

            ### Step 2

            Wait for the email.

            ## Payment

            ### Step 3

            Pay.

            """.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public void A_guide_with_sections_is_schema_version_2_with_a_kind_on_every_entry()
    {
        var root = JsonDocument.Parse(NativeGuideExporter.Serialize(Sectioned())).RootElement;

        root.GetProperty("schemaVersion").GetInt32().Should().Be(2);
        var steps = root.GetProperty("guide").GetProperty("steps").EnumerateArray().ToList();
        steps.Select(s => s.GetProperty("kind").GetString()).Should().Equal("step", "section", "step", "section", "step");
        steps[1].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("id", "kind", "title");
        steps[1].GetProperty("title").GetString().Should().Be("Checkout #1 <now>");
        steps[2].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("id", "kind", "number", "action", "instructionHtml", "instructionText");
        steps.Where(s => s.GetProperty("kind").GetString() == "step").Select(s => s.GetProperty("number").GetInt32()).Should().Equal(1, 2, 3);
        steps[0].GetProperty("image").GetProperty("path").GetString().Should().Be("images/step-001.png");
    }

    [Fact]
    public void The_print_view_has_an_h2_per_section_and_each_list_carries_the_numbering_on()
    {
        var html = GuidePrintView.Render(Sectioned(), "https://export.nabu.invalid", English);

        html.Should().Contain("3 steps · by Ada _Admin_")
            .And.Contain("</header>\n<ol class=\"steps\">\n<li class=\"step\" id=\"step-1\">")
            .And.Contain("</ol>\n<h2>Checkout #1 &lt;now&gt;</h2>\n<ol class=\"steps\" start=\"2\">\n<li class=\"step\" id=\"step-2\">")
            .And.Contain("</ol>\n<h2>Payment</h2>\n<ol class=\"steps\" start=\"3\">\n<li class=\"step\" id=\"step-3\">")
            .And.EndWith("</li>\n</ol>\n</body>\n</html>\n");
        html.Split("<ol").Length.Should().Be(html.Split("</ol>").Length);
    }

    [Fact]
    public void Markdown_writes_a_callout_as_a_quote_that_starts_with_its_label()
    {
        var markdown = MarkdownGuideExporter.Render(WithCallouts(), English);

        markdown.Should().Contain(
            """
            ## Step 1

            Click **Order**

            ![Screenshot of step 1: Click Order](images/step-001.png)

            > **Warning:** Orders over **£2,000** need approval.
            >
            > Ask first.

            ## Step 2

            Wait for the email.

            > **Tip:** Keep the order number.

            """.Replace("\r\n", "\n", StringComparison.Ordinal));
        markdown.Should().Contain("*2 steps ·", "EDT-07: callouts are not steps");
    }

    [Fact]
    public void A_guide_with_callouts_is_schema_version_2_and_a_callout_has_its_style_and_text()
    {
        var root = JsonDocument.Parse(NativeGuideExporter.Serialize(WithCallouts())).RootElement;

        root.GetProperty("schemaVersion").GetInt32().Should().Be(2);
        var steps = root.GetProperty("guide").GetProperty("steps").EnumerateArray().ToList();
        steps.Select(s => s.GetProperty("kind").GetString()).Should().Equal("step", "callout", "step", "callout");
        steps[1].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("id", "kind", "instructionHtml", "instructionText", "style");
        steps[1].GetProperty("style").GetString().Should().Be("warning");
        steps[3].GetProperty("style").GetString().Should().Be("tip");
        steps.Where(s => s.GetProperty("kind").GetString() == "step").Select(s => s.GetProperty("number").GetInt32()).Should().Equal(1, 2);
    }

    [Fact]
    public void The_print_view_ends_the_list_at_a_callout_labels_it_and_carries_the_numbering_on()
    {
        var html = GuidePrintView.Render(WithCallouts(), "https://export.nabu.invalid", English);

        html.Should().Contain("</li>\n</ol>\n<div class=\"callout callout-warning\" role=\"note\"><div class=\"callout-label\">Warning</div><div class=\"text\"><p>Orders over <strong>£2,000</strong> need approval.</p><p>Ask first.</p></div></div>\n<ol class=\"steps\" start=\"2\">")
            .And.Contain("<div class=\"callout callout-tip\" role=\"note\">")
            .And.EndWith("</div></div>\n</body>\n</html>\n");
        html.Split("<ol").Length.Should().Be(html.Split("</ol>").Length);
    }

    [Fact]
    public async Task Zip_exports_hold_the_document_then_the_images_stored_uncompressed()
    {
        var guide = Guide("Order a laptop");
        await File.WriteAllBytesAsync(guide.ImagePath(guide.Steps[0].Image!), [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var reported = new List<int>();
        var progress = new ExportProgress((p, _) =>
        {
            reported.Add(p);
            return Task.CompletedTask;
        });

        foreach (IGuideExporter exporter in new IGuideExporter[] { new MarkdownGuideExporter(English), new NativeGuideExporter() })
        {
            reported.Clear();
            using var output = new MemoryStream();
            await exporter.WriteAsync(guide, output, progress, TestContext.Current.CancellationToken);

            using var zip = new ZipArchive(new MemoryStream(output.ToArray()), ZipArchiveMode.Read);
            zip.Entries.Select(e => e.FullName).Should().Equal(exporter.Format == ExportFormat.Markdown ? "guide.md" : "guide.json", "images/step-001.png");
            zip.Entries[1].CompressedLength.Should().Be(zip.Entries[1].Length, "PNG files are already compressed");
            using var image = zip.Entries[1].Open();
            using var copy = new MemoryStream();
            await image.CopyToAsync(copy, TestContext.Current.CancellationToken);
            copy.ToArray().Should().Equal(1, 2, 3, 4);
            using var reader = new StreamReader(zip.Entries[0].Open(), Encoding.UTF8);
            (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().NotStartWith("﻿", "no byte-order mark");
            reported.Should().BeInAscendingOrder().And.EndWith(100);
        }
    }

    [Fact]
    public void The_print_view_encodes_names_allows_nothing_from_elsewhere_and_has_no_script()
    {
        using var culture = Nabu.Infrastructure.Localization.CultureScope.For("en-GB");
        var html = GuidePrintView.Render(Guide("Order <script>alert(1)</script>"), "https://export.nabu.invalid", English);

        html.Should().Contain("<title>Order &lt;script&gt;alert(1)&lt;/script&gt;</title>")
            .And.Contain("<h1>Order &lt;script&gt;alert(1)&lt;/script&gt;</h1>")
            .And.Contain("2 steps · by Ada _Admin_ · updated 5 Dec 2026 · recorded on shop.example.com")
            .And.Contain("content=\"default-src 'none'; img-src https://export.nabu.invalid; style-src 'unsafe-inline'\"")
            .And.Contain("<img src=\"images/step-001.png\" width=\"640\" height=\"400\" alt=\"Screenshot of step 1: Click Order\">")
            .And.Contain("<div class=\"text\"><p>Click <strong>Order</strong></p></div>")
            .And.NotContain("<script")
            .And.NotContain("loading=");
        GuidePrintView.Footer("A & B <c>").Should().Contain("A &amp; B &lt;c&gt;").And.Contain("class=\"pageNumber\"").And.Contain("class=\"totalPages\"");
    }

    [Fact]
    public void SHR10_the_print_view_in_the_browser_is_the_pdfs_with_its_nonce_the_readers_images_and_only_the_print_script_ADR_0080()
    {
        var html = GuidePrintView.RenderForBrowser(Guide("Order <script>alert(1)</script>"), English, image => "/guides/g/steps/" + image.FileName + "/image", "n0nce", "/js/print-view.js");

        html.Should().Contain("<h1>Order &lt;script&gt;alert(1)&lt;/script&gt;</h1>")
            .And.Contain("<style nonce=\"n0nce\">")
            .And.Contain("content=\"default-src 'none'; img-src &#39;self&#39;; script-src &#39;self&#39;; style-src 'unsafe-inline'\"")
            .And.Contain("<script src=\"/js/print-view.js\" defer></script>")
            .And.Contain("<img src=\"/guides/g/steps/step-001.png/image\" width=\"640\" height=\"400\" alt=\"Screenshot of step 1: Click Order\">")
            .And.Contain("<div class=\"text\"><p>Click <strong>Order</strong></p></div>")
            .And.Contain("<meta name=\"viewport\"", "it is read on screen before it is printed");
        System.Text.RegularExpressions.Regex.Matches(html, "<script").Should().ContainSingle("the guide's own text never becomes a script");
    }

    [Fact]
    public void Progress_of_a_phase_is_scaled_into_its_part_of_the_whole()
    {
        var reported = new List<int>();
        var whole = new ExportProgress((p, _) =>
        {
            reported.Add(p);
            return Task.CompletedTask;
        });

        var images = whole.Part(0, 60);
        var file = whole.Part(60, 95);
        _ = images.ReportAsync(50, CancellationToken.None);
        _ = images.ReportAsync(100, CancellationToken.None);
        _ = file.ReportAsync(0, CancellationToken.None);
        _ = file.Part(10, 100).ReportAsync(100, CancellationToken.None);
        _ = file.ReportAsync(250, CancellationToken.None);

        reported.Should().Equal(30, 60, 60, 95, 95);
    }

    /// <summary>GEN-06: step 1, the heading "Checkout #1 &lt;now&gt;", step 2, the heading "Payment", step 3.</summary>
    private ExportDocument Sectioned()
    {
        var guide = Guide("Order a laptop");
        return guide with
        {
            Steps =
            [
                guide.Steps[0],
                new ExportStep(Guid.CreateVersion7(), null, StepActionType.Manual, "<p>Checkout #1 &lt;now&gt;</p>", "Checkout #1 <now>", null, null, null, null, StepKind.Section),
                guide.Steps[1] with { Number = 2 },
                new ExportStep(Guid.CreateVersion7(), null, StepActionType.Manual, "<p>Payment</p>", "Payment", null, null, null, null, StepKind.Section),
                new ExportStep(Guid.CreateVersion7(), 3, StepActionType.Manual, "<p>Pay.</p>", "Pay.", null, null, null, null),
            ],
        };
    }

    /// <summary>EDT-07: step 1, a warning of two paragraphs, step 2, a tip.</summary>
    private ExportDocument WithCallouts()
    {
        var guide = Guide("Order a laptop");
        return guide with
        {
            Steps =
            [
                guide.Steps[0],
                new ExportStep(Guid.CreateVersion7(), null, StepActionType.Manual, "<p>Orders over <strong>£2,000</strong> need approval.</p><p>Ask first.</p>", "Orders over £2,000 need approval. Ask first.", null, null, null, null, StepKind.Callout, CalloutStyle.Warning),
                guide.Steps[1],
                new ExportStep(Guid.CreateVersion7(), null, StepActionType.Manual, "<p>Keep the order number.</p>", "Keep the order number.", null, null, null, null, StepKind.Callout, CalloutStyle.Tip),
            ],
        };
    }

    private ExportDocument Guide(string title) => new(
        Guid.CreateVersion7(),
        title,
        "<p>Before you start: <strong>ask</strong> your manager.</p>",
        "Before you start: ask your manager.",
        "Ada _Admin_",
        "shop.example.com",
        GuideStatus.Published,
        Created,
        Updated,
        Exported,
        _images.FullName,
        [
            new ExportStep(Guid.CreateVersion7(), 1, StepActionType.Click, "<p>Click <strong>Order</strong></p>", "Click Order", "https://shop.example.com/", "Shop", "Dell XPS", new ExportImage("step-001.png", 640, 400)),
            new ExportStep(Guid.CreateVersion7(), 2, StepActionType.Manual, "<p>Wait for the email.</p>", "Wait for the email.", null, null, null, null),
        ]);
}
