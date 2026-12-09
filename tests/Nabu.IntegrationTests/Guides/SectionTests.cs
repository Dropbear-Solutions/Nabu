using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Recordings;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// GEN-06, EDT-07 and EDT-08 (ADR 0033): a recording that moves between pages gets section headings; they are rows of
/// the guide that are shown as headings everywhere, have no number, image or layers, and can be added, renamed and
/// removed (their steps stay) by the people who can edit the guide. Callouts are rows too, with a style.
/// </summary>
public sealed class SectionTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private const string Claims = "https://expenses.example.com/claims";
    private const string NewClaim = "https://expenses.example.com/claims/new";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    [Fact]
    public async Task A_recording_across_pages_gets_a_heading_per_page_and_steps_are_numbered_straight_through()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var recording = await Recorder.RecordGuideAsync(
            app.Factory,
            ed,
            Recorder.Navigate(1, Claims, "Claims"),
            Recorder.Click(2, "New claim", "#new", url: Claims, title: "Claims"),
            Recorder.Click(3, "Amount", "#amount", tag: "input", inputType: "text", url: NewClaim, title: "New claim"),
            Recorder.Input(4, "Amount", "#amount", "42.50", url: NewClaim, title: "New claim"),
            Recorder.Click(5, "Submit expense", "#submit", url: NewClaim, title: "New claim"));
        recording.Status.Should().Be("Complete");
        var guideId = recording.GuideId!.Value;

        // The API says what each row is; only steps have a number.
        var rows = await RowsAsync(guideId);
        rows.Select(r => r.GetProperty("kind").GetString()).Should().Equal("Section", "Step", "Step", "Section", "Step", "Step");
        rows.Select(Number).Should().Equal(null, 1, 2, null, 3, 4);
        rows.Select(r => r.GetProperty("instructionHtml").GetString()).Should().Equal(
            "<p>Claims</p>",
            "<p>Go to <a href=\"https://expenses.example.com/claims\" rel=\"noopener noreferrer nofollow\" target=\"_blank\">Claims</a></p>",
            "<p>Click the <strong>New claim</strong> button</p>",
            "<p>New claim</p>",
            "<p>Type \"42.50\" into <strong>Amount</strong></p>",
            "<p>Click the <strong>Submit expense</strong> button</p>");
        rows[0].GetProperty("image").ValueKind.Should().Be(JsonValueKind.Null);
        rows[0].GetProperty("view").ValueKind.Should().Be(JsonValueKind.Null);

        // A heading is only its title: no image, layers, target, typed value or page.
        var sections = await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().Where(s => s.GuideId == guideId && s.Kind == StepKind.Section).ToListAsync(Token));
        sections.Should().HaveCount(2).And.AllSatisfy(s =>
        {
            new[] { s.ImageBlobKey, s.ViewJson, s.TargetJson, s.TypedValue, s.PageUrl }.Should().AllBeEquivalentTo((string?)null);
            s.ImageSourceHash.Should().BeNull();
            s.NeedsReview.Should().BeFalse();
        });
        sections.Select(s => s.InstructionText).Should().BeEquivalentTo("Claims", "New claim");

        // Image work skips headings: every step was rendered, and a heading has no image to ask for.
        foreach (var step in rows.Where(r => r.GetProperty("kind").GetString() == "Step"))
        {
            (await app.Factory.RenditionsAsync(step.GetProperty("id").GetGuid())).Should().NotBeEmpty();
        }

        (await Ed.GetAsync($"/guides/{guideId}/steps/{rows[0].GetProperty("id").GetGuid()}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The viewer: headings under the guide's h1, each with its own list that carries the numbering on.
        var page = await Ed.OpenAsync($"/guides/{guideId}");
        page.QuerySelectorAll("article.guide h2.guide-section").Select(h => h.TextContent).Should().Equal("Claims", "New claim");
        page.QuerySelector("article.guide > header")!.TextContent.Should().Contain("4 steps");
        var lists = page.QuerySelectorAll("ol.guide-steps").ToList();
        lists.Should().HaveCount(2);
        lists.Select(l => l.GetAttribute("start")).Should().Equal(null, "3");
        page.QuerySelectorAll("ol.guide-steps > li .step-number").Select(n => n.TextContent).Should().Equal("1", "2", "3", "4");
        lists[1].PreviousElementSibling!.TextContent.Should().Be("New claim");
        page.QuerySelector("#step-3 img")!.GetAttribute("alt").Should().Be("Screenshot of step 3: Type \"42.50\" into Amount", "A11Y-03: the step's text describes its screenshot");

        // The library counts steps, not headings.
        var list = await Ed.SendJsonAsync(HttpMethod.Get, "/api/v1/guides?pageSize=100");
        var item = (await list.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == guideId);
        item.GetProperty("stepCount").GetInt32().Should().Be(4);
    }

    [Fact]
    public async Task A_recording_of_one_page_has_no_headings()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var recording = await Recorder.RecordGuideAsync(app.Factory, ed, Recorder.Navigate(1), Recorder.Click(2, "New claim", "#new"), Recorder.Click(3, "Save", "#save"));

        var rows = await RowsAsync(recording.GuideId!.Value);

        rows.Select(r => r.GetProperty("kind").GetString()).Should().Equal("Step", "Step", "Step");
        rows.Select(Number).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task The_shared_page_and_the_editor_show_headings_too()
    {
        var guide = await SectionedGuideAsync("Headings everywhere");
        var link = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" });
        var url = new Uri((await link.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("url").GetString()!).PathAndQuery;

        using var anonymous = new TestBrowser(app.Factory);
        var shared = await anonymous.OpenAsync(url);
        shared.QuerySelectorAll("h2.guide-section").Select(h => h.TextContent).Should().Equal("Checkout", "Payment");
        shared.QuerySelectorAll("ol.guide-steps > li .step-number").Select(n => n.TextContent).Should().Equal("1", "2", "3");

        // The editor gets every row with its kind, and a template for headings: an h2 holding the title field.
        var editor = await Ed.OpenAsync($"/guides/{guide.Id}/edit");
        var data = JsonDocument.Parse(editor.QuerySelector("script#editor-data")!.TextContent).RootElement.GetProperty("steps").EnumerateArray().ToList();
        data.Select(r => r.GetProperty("kind").GetString()).Should().Equal("Section", "Step", "Step", "Section", "Step");
        data.Select(Number).Should().Equal(null, 1, 2, null, 3);
        var template = editor.QuerySelector("template#section-template") as AngleSharp.Html.Dom.IHtmlTemplateElement;
        template!.Content.QuerySelector("h2 input.section-title")!.GetAttribute("maxlength").Should().Be(Step.SectionTitleMaxLength.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // EDT-08: and a toggle that collapses the section: a named button that says whether its rows are shown.
        var toggle = template.Content.QuerySelector("button.section-toggle")!;
        (toggle.GetAttribute("type"), toggle.GetAttribute("aria-expanded"), toggle.GetAttribute("data-action")).Should().Be(("button", "true", "toggle-section"));
        toggle.TextContent.Trim().Should().Be("Steps of this section");
    }

    [Fact]
    public async Task Editors_rename_a_heading_as_plain_text_and_people_who_can_only_read_cannot()
    {
        var guide = await SectionedGuideAsync("Renaming");
        await app.Factory.ShareAsync(guide.Id, GuideFixture.Vic, SharePermission.View);
        var section = (await RowsAsync(guide.Id))[0];
        var url = $"/api/v1/guides/{guide.Id}/steps/{guide.Checkout}";

        // Formatting and scripts are dropped; the title is one line of plain text, stored escaped like generated text.
        var renamed = await SendAsync(HttpMethod.Patch, url, new { rowVersion = section.GetProperty("rowVersion").GetString(), instructionHtml = "<p><strong>Check</strong>out\n   &amp; pay<script>alert(1)</script></p>" });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        var answer = await renamed.Content.ReadFromJsonAsync<JsonElement>(Token);
        answer.GetProperty("step").GetProperty("instructionHtml").GetString().Should().Be("<p>Checkout &amp; pay</p>");
        answer.GetProperty("step").GetProperty("kind").GetString().Should().Be("Section");
        answer.GetProperty("step").GetProperty("number").ValueKind.Should().Be(JsonValueKind.Null);
        answer.GetProperty("steps").EnumerateArray().Select(Number).Should().Equal(null, 1, 2, null, 3);
        (await GuideData.QueryAsync(app.Factory, db => db.Steps.Where(s => s.Id == guide.Checkout).Select(s => s.InstructionText).SingleAsync(Token))).Should().Be("Checkout & pay");
        (await app.Browser(GuideFixture.Vic).OpenAsync($"/guides/{guide.Id}")).QuerySelector("h2.guide-section")!.TextContent.Should().Be("Checkout & pay");

        // A heading needs a title, and a short one.
        var rowVersion = answer.GetProperty("step").GetProperty("rowVersion").GetString();
        var empty = await SendAsync(HttpMethod.Patch, url, new { rowVersion, instructionHtml = "<p>  <br></p>" });
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await empty.Content.ReadAsStringAsync(Token)).Should().Contain("Enter a section title.");
        (await SendAsync(HttpMethod.Patch, url, new { rowVersion, instructionHtml = new string('x', Step.SectionTitleMaxLength + 1) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Only people who can edit the guide: a reader is refused (403), someone who cannot see it gets 404.
        var vic = await app.Browser(GuideFixture.Vic).SendJsonAsync(HttpMethod.Patch, url, new { rowVersion, instructionHtml = "<p>Vic's</p>" });
        vic.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var nia = await app.Browser(GuideFixture.Nia).SendJsonAsync(HttpMethod.Patch, url, new { rowVersion, instructionHtml = "<p>Nia's</p>" });
        nia.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await RowsAsync(guide.Id))[0].GetProperty("instructionHtml").GetString().Should().Be("<p>Checkout &amp; pay</p>");
    }

    [Fact]
    public async Task Removing_a_heading_keeps_its_steps_and_can_be_undone()
    {
        var guide = await SectionedGuideAsync("Removing");
        await app.Factory.ShareAsync(guide.Id, GuideFixture.Vic, SharePermission.View);
        var rows = await RowsAsync(guide.Id);
        var payment = rows[3];
        var url = $"/api/v1/guides/{guide.Id}/steps/{guide.Payment}?rowVersion={Uri.EscapeDataString(payment.GetProperty("rowVersion").GetString()!)}";

        (await app.Browser(GuideFixture.Vic).SendJsonAsync(HttpMethod.Delete, url)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a reader cannot remove a heading");
        var removed = await SendAsync(HttpMethod.Delete, url);

        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        var order = (await removed.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("steps").EnumerateArray().ToList();
        order.Select(p => p.GetProperty("id").GetGuid()).Should().Equal(guide.Checkout, guide.Steps[0], guide.Steps[1], guide.Steps[2]);
        order.Select(Number).Should().Equal(null, 1, 2, 3);
        var page = await app.Browser(GuideFixture.Vic).OpenAsync($"/guides/{guide.Id}");
        page.QuerySelectorAll("h2.guide-section").Select(h => h.TextContent).Should().Equal("Checkout");
        page.QuerySelectorAll("ol.guide-steps > li").Should().HaveCount(3, "the steps of the removed section stay");

        var restored = await SendAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/steps/{guide.Payment}/restore");
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync(guide.Id)).Select(r => r.GetProperty("id").GetGuid()).Should().Equal(guide.Checkout, guide.Steps[0], guide.Steps[1], guide.Payment, guide.Steps[2]);
    }

    [Fact]
    public async Task Steps_still_reorder_across_headings_and_headings_cannot_be_copied_or_given_an_image()
    {
        var guide = await SectionedGuideAsync("Reordering");
        var url = $"/api/v1/guides/{guide.Id}/steps";

        // Every row is in the order, headings included; moving a step past a heading moves it into that section.
        var moved = await SendAsync(HttpMethod.Put, $"{url}/order", new { stepIds = new[] { guide.Checkout, guide.Steps[0], guide.Payment, guide.Steps[1], guide.Steps[2] } });
        moved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await moved.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("steps").EnumerateArray().Select(Number).Should().Equal(null, 1, null, 2, 3);
        (await SendAsync(HttpMethod.Put, $"{url}/order", new { stepIds = guide.Steps })).StatusCode.Should().Be(HttpStatusCode.Conflict, "headings are rows of the order too");

        // A heading is added with its own button (EDT-08), not duplicated, and never gets an image.
        var copy = await SendAsync(HttpMethod.Post, $"{url}/{guide.Checkout}/duplicate");
        copy.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await copy.Content.ReadAsStringAsync(Token)).Should().Contain("Only steps and callouts can be duplicated.");
        var section = (await RowsAsync(guide.Id))[0];
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(TestImages.Png(40, 40)) { Headers = { ContentType = new("image/png") } }, "image", "heading.png" },
            { new StringContent(section.GetProperty("rowVersion").GetString()!), "rowVersion" },
        };
        using var upload = new HttpRequestMessage(HttpMethod.Post, new Uri($"{url}/{guide.Checkout}/image", UriKind.Relative)) { Content = form };
        upload.Headers.Add("RequestVerificationToken", await Ed.AntiforgeryTokenAsync());
        var image = await Ed.Client.SendAsync(upload, Token);
        image.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await image.Content.ReadAsStringAsync(Token)).Should().Contain("Only a step can have an image.");
        (await SendAsync(HttpMethod.Patch, $"{url}/{guide.Checkout}", new { rowVersion = section.GetProperty("rowVersion").GetString(), view = new { crop = new { x = 0, y = 0, width = 50, height = 50 } } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // A step added after a heading goes into its section.
        var added = await SendAsync(HttpMethod.Post, url, new { afterStepId = guide.Payment, instructionHtml = "<p>Check the total</p>" });
        added.StatusCode.Should().Be(HttpStatusCode.Created);
        (await added.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step").GetProperty("number").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Editors_add_headings_and_callouts_where_they_ask_and_only_a_callout_has_a_style()
    {
        var guide = await SectionedGuideAsync("Adding rows");
        var url = $"/api/v1/guides/{guide.Id}/steps";

        // EDT-08: a heading needs a title, kept as plain text.
        (await SendAsync(HttpMethod.Post, url, new { afterStepId = guide.Steps[0], kind = "Section", instructionHtml = "<p> </p>" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var heading = await SendAsync(HttpMethod.Post, url, new { afterStepId = guide.Steps[0], kind = "Section", instructionHtml = "<p>Approval <em>first</em></p>" });
        heading.StatusCode.Should().Be(HttpStatusCode.Created);
        var headingRow = (await heading.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step");
        headingRow.GetProperty("kind").GetString().Should().Be("Section");
        headingRow.GetProperty("instructionHtml").GetString().Should().Be("<p>Approval first</p>");

        // EDT-07: a callout keeps its (sanitised) rich text and has no number; without a style it is a tip.
        var warning = await SendAsync(HttpMethod.Post, url, new { afterStepId = guide.Steps[1], kind = "Callout", calloutStyle = "Warning", instructionHtml = "<p>Claims over <strong>£500</strong> need a receipt.<script>alert(1)</script></p>" });
        warning.StatusCode.Should().Be(HttpStatusCode.Created);
        var callout = (await warning.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step");
        callout.GetProperty("kind").GetString().Should().Be("Callout");
        callout.GetProperty("calloutStyle").GetString().Should().Be("Warning");
        callout.GetProperty("number").ValueKind.Should().Be(JsonValueKind.Null);
        callout.GetProperty("instructionHtml").GetString().Should().Be("<p>Claims over <strong>£500</strong> need a receipt.</p>");
        var tip = await SendAsync(HttpMethod.Post, url, new { kind = "Callout", instructionHtml = "<p>Have the receipt ready.</p>" });
        (await tip.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step").GetProperty("calloutStyle").GetString().Should().Be("Tip");
        var rows = await RowsAsync(guide.Id);
        rows.Select(r => r.GetProperty("kind").GetString()).Should().Equal("Callout", "Section", "Step", "Section", "Step", "Callout", "Section", "Step");
        rows.Select(Number).Should().Equal(null, null, 1, null, 2, null, null, 3);

        // Only a callout has a style, and it changes in place.
        // (Adding the tip first moved every row, so the callout's row version is the one listed now.)
        var current = rows.Single(r => r.GetProperty("id").GetGuid() == callout.GetProperty("id").GetGuid());
        var changed = await SendAsync(HttpMethod.Patch, $"{url}/{callout.GetProperty("id").GetGuid()}", new { rowVersion = current.GetProperty("rowVersion").GetString(), calloutStyle = "Danger" });
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await changed.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step").GetProperty("calloutStyle").GetString().Should().Be("Danger");
        var step = rows[2];
        var styled = await SendAsync(HttpMethod.Patch, $"{url}/{step.GetProperty("id").GetGuid()}", new { rowVersion = step.GetProperty("rowVersion").GetString(), calloutStyle = "Tip" });
        styled.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await styled.Content.ReadAsStringAsync(Token)).Should().Contain("Only callouts have a style.");
        (await SendAsync(HttpMethod.Post, url, new { kind = "Step", calloutStyle = "Tip" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await SendAsync(HttpMethod.Post, url, new { kind = "Callout", calloutStyle = "Shout" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // A callout is duplicated with its style, right after it.
        var copy = await SendAsync(HttpMethod.Post, $"{url}/{callout.GetProperty("id").GetGuid()}/duplicate");
        copy.StatusCode.Should().Be(HttpStatusCode.Created);
        (await copy.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step").GetProperty("calloutStyle").GetString().Should().Be("Danger");

        // Readers see callouts as notes between the lists of steps, labelled, and the numbering carries on past them.
        var viewer = await Ed.OpenAsync($"/guides/{guide.Id}");
        var notes = viewer.QuerySelectorAll(".guide-callout[role=note]");
        notes.Select(n => n.QuerySelector(".guide-callout-label")!.TextContent).Should().Equal("Tip", "Danger", "Danger");
        notes[1].QuerySelector(".guide-callout-text strong")!.TextContent.Should().Be("£500");
        notes[1].ClassList.Should().Contain("alert-danger");
        viewer.QuerySelectorAll("ol.guide-steps").Select(o => o.GetAttribute("start")).Should().Equal(null, "2", "3");
        viewer.QuerySelectorAll("ol.guide-steps > li .step-number").Select(n => n.TextContent).Should().Equal("1", "2", "3");
        viewer.QuerySelector("article.guide header")!.TextContent.Should().Contain("3 steps", "callouts are not steps");
    }

    [Fact]
    public async Task Exports_show_callouts_with_their_label()
    {
        var guide = await SectionedGuideAsync("Exporting callouts");
        var added = await SendAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/steps", new { afterStepId = guide.Steps[0], kind = "Callout", calloutStyle = "Note", instructionHtml = "<p>The ledger opens <em>read-only</em> at first.</p>" });
        added.StatusCode.Should().Be(HttpStatusCode.Created);

        var (_, _, markdown) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Markdown"));
        Encoding.UTF8.GetString(Exports.ZipEntries(markdown).Single(e => e.Key == "guide.md").Value)
            .Should().Contain("### Step 1\n\nOpen the ledger\n\n> **Note:** The ledger opens *read-only* at first.\n\n### Step 2\n\n");

        var (_, _, native) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Native"));
        var entries = JsonDocument.Parse(Exports.ZipEntries(native).Single(e => e.Key == "guide.json").Value).RootElement.GetProperty("guide").GetProperty("steps").EnumerateArray().ToList();
        entries.Select(e => e.GetProperty("kind").GetString()).Should().Equal("section", "step", "callout", "step", "section", "step");
        entries[2].GetProperty("style").GetString().Should().Be("note");

        var (_, _, pdf) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Pdf"));
        Exports.PdfText(pdf).Should().Contain("Note").And.Contain("read-only at first");
    }

    [Fact]
    public async Task Exports_show_headings_and_the_guide_file_is_version_2_only_with_them()
    {
        var guide = await SectionedGuideAsync("Exporting");
        var (_, _, markdown) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Markdown"));
        var document = Encoding.UTF8.GetString(Exports.ZipEntries(markdown).Single(e => e.Key == "guide.md").Value);
        document.Should().Contain("*3 steps · by ed")
            .And.Contain("\n\n## Checkout\n\n### Step 1\n\nOpen the ledger\n\n### Step 2\n\n")
            .And.Contain("\n\n## Payment\n\n### Step 3\n\n");

        var (_, _, native) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Native"));
        var root = JsonDocument.Parse(Exports.ZipEntries(native).Single(e => e.Key == "guide.json").Value).RootElement;
        root.GetProperty("schemaVersion").GetInt32().Should().Be(2);
        var entries = root.GetProperty("guide").GetProperty("steps").EnumerateArray().ToList();
        entries.Select(e => e.GetProperty("kind").GetString()).Should().Equal("section", "step", "step", "section", "step");
        entries[0].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("id", "kind", "title");
        entries[0].GetProperty("title").GetString().Should().Be("Checkout");
        entries.Where(e => e.GetProperty("kind").GetString() == "step").Select(e => e.GetProperty("number").GetInt32()).Should().Equal(1, 2, 3);

        var (_, _, pdf) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Pdf"));
        Exports.PdfText(pdf).Should().Contain("Checkout").And.Contain("Payment").And.Contain("Open the ledger");

        // Without headings, the file stays version 1, as v0.1 wrote it.
        var plain = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Exporting plainly", steps: ["Open the ledger"]);
        var (_, _, file) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(plain, "Native"));
        var v1 = JsonDocument.Parse(Exports.ZipEntries(file).Single(e => e.Key == "guide.json").Value).RootElement;
        v1.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        v1.GetProperty("guide").GetProperty("steps")[0].TryGetProperty("kind", out _).Should().BeFalse();
    }

    [Fact]
    public async Task EDT07_a_callout_inside_a_steps_text_is_kept_and_shown_by_readers_and_every_export()
    {
        var guide = await SectionedGuideAsync("Callouts in steps");
        var rows = await RowsAsync(guide.Id);
        var step = rows.Single(r => r.GetProperty("id").GetGuid() == guide.Steps[0]);

        // The editor writes each line of a callout as its own element; the server keeps one callout of paragraphs.
        var html = "<p>Open the ledger</p><div class=\"nabu-callout\" data-callout=\"warning\" onclick=\"alert(1)\">Save your claim <strong>first</strong>.</div>"
            + "<div class=\"nabu-callout\" data-callout=\"warning\">It is not kept otherwise.<script>alert(1)</script></div>";
        var saved = await SendAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}/steps/{guide.Steps[0]}", new { rowVersion = step.GetProperty("rowVersion").GetString(), instructionHtml = html });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await saved.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step").GetProperty("instructionHtml").GetString().Should().Be(
            "<p>Open the ledger</p><div class=\"nabu-callout\" data-callout=\"warning\"><p>Save your claim <strong>first</strong>.</p><p>It is not kept otherwise.</p></div>");
        (await GuideData.QueryAsync(app.Factory, db => db.Steps.Where(s => s.Id == guide.Steps[0]).Select(s => s.InstructionText).SingleAsync(Token)))
            .Should().Be("Open the ledger\nSave your claim first.\nIt is not kept otherwise.", "search and screenshots' descriptions read the callout's words");

        // A callout row holds no callout of its own, and a heading stays plain text.
        var added = await SendAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/steps", new { afterStepId = guide.Steps[1], kind = "Callout", calloutStyle = "Tip", instructionHtml = "<div class=\"nabu-callout\" data-callout=\"danger\">Inner</div>" });
        (await added.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step").GetProperty("instructionHtml").GetString().Should().Be("Inner");

        // The shared page shows it as a note that says what it is.
        var link = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" });
        var url = new Uri((await link.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("url").GetString()!).PathAndQuery;
        using var anonymous = new TestBrowser(app.Factory);
        var shared = await anonymous.OpenAsync(url);
        var note = shared.QuerySelector("#step-1 .step-text .callout.callout-warning")!;
        note.GetAttribute("role").Should().Be("note");
        note.QuerySelector(".callout-label")!.TextContent.Trim().Should().Be("Warning");
        note.QuerySelectorAll("p").Select(p => p.TextContent).Should().Equal("Save your claim first.", "It is not kept otherwise.");
        shared.QuerySelector(".nabu-callout").Should().BeNull("readers get the labelled note, not the stored element");

        var (_, _, markdown) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Markdown"));
        Encoding.UTF8.GetString(Exports.ZipEntries(markdown).Single(e => e.Key == "guide.md").Value)
            .Should().Contain("### Step 1\n\nOpen the ledger\n\n> **Warning:** Save your claim **first**.\n>\n> It is not kept otherwise.\n\n### Step 2");

        var (_, _, native) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Native"));
        var entries = JsonDocument.Parse(Exports.ZipEntries(native).Single(e => e.Key == "guide.json").Value).RootElement.GetProperty("guide").GetProperty("steps").EnumerateArray().ToList();
        entries[1].GetProperty("instructionHtml").GetString().Should().Contain("<div class=\"nabu-callout\" data-callout=\"warning\">");

        var (_, _, docx) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Word"));
        using (var word = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(docx), isEditable: false))
        {
            var tables = word.MainDocumentPart!.Document!.Body!.Elements<DocumentFormat.OpenXml.Wordprocessing.Table>().ToList();
            tables.Select(t => t.Elements<DocumentFormat.OpenXml.Wordprocessing.TableRow>().First().InnerText).Should().Equal("Warning", "Tip");
            tables[0].InnerText.Should().Contain("It is not kept otherwise.");
        }

        var (_, _, pdf) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Pdf"));
        Exports.PdfText(pdf).Should().Contain("Warning").And.Contain("It is not kept otherwise.");

        var (_, _, page) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Html"));
        Encoding.UTF8.GetString(page).Should().Contain("<div class=\"callout callout-warning\" role=\"note\"><div class=\"callout-label\">Warning</div><p>Save your claim <strong>first</strong>.</p>");
    }

    private static int? Number(JsonElement row) => row.GetProperty("number").ValueKind == JsonValueKind.Null ? null : row.GetProperty("number").GetInt32();

    /// <summary>A guide of Ed's: heading "Checkout", two steps, heading "Payment", one step.</summary>
    private async Task<SectionedGuide> SectionedGuideAsync(string title)
    {
        var id = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, title, steps: ["Open the ledger", "Find the claim", "Pay the claim"]);
        var checkout = await app.Factory.AddSectionAsync(id, "Checkout", 0);
        var payment = await app.Factory.AddSectionAsync(id, "Payment", 3);
        var steps = await GuideData.QueryAsync(app.Factory, db => db.Steps.Where(s => s.GuideId == id && s.Kind == StepKind.Step).OrderBy(s => s.SortOrder).Select(s => s.Id).ToListAsync(Token));
        return new SectionedGuide(id, checkout, payment, steps);
    }

    private async Task<List<JsonElement>> RowsAsync(Guid guideId)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("steps").EnumerateArray()];
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null) => Ed.SendJsonAsync(method, url, body);

    private sealed record SectionedGuide(Guid Id, Guid Checkout, Guid Payment, IReadOnlyList<Guid> Steps);
}
