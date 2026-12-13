using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Storage;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// EDT-09 to EDT-11 through the step API: merging a step with the next one (choosing whose screenshot to keep when
/// both have one), taking a screenshot off a step, and inserting rows of another guide, whose blurred regions are
/// drawn into the copies so they cannot be uncovered, and which remember where they came from (ADR 0077).
/// </summary>
public sealed class StepCompositionTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    [Fact]
    public async Task Merging_adds_the_next_steps_text_and_the_next_step_can_be_restored()
    {
        // The seeded guide: step 1 with a screenshot, step 2 text only.
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Merging text");
        var rows = await RowsAsync(Ed, seeded.Id);
        var url = $"/api/v1/guides/{seeded.Id}/steps";

        var merged = await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{rows[0].Id}/merge", new { rowVersion = rows[0].RowVersion, nextRowVersion = rows[1].RowVersion });
        merged.StatusCode.Should().Be(HttpStatusCode.OK, await merged.Content.ReadAsStringAsync(Token));
        var answer = await merged.Content.ReadFromJsonAsync<JsonElement>(Token);
        answer.GetProperty("step").GetProperty("instructionHtml").GetString().Should().Be(rows[0].InstructionHtml + rows[1].InstructionHtml);
        answer.GetProperty("step").GetProperty("image").ValueKind.Should().Be(JsonValueKind.Object, "the first step keeps its screenshot");
        answer.GetProperty("steps").GetArrayLength().Should().Be(1);
        answer.TryGetProperty("added", out _).Should().BeFalse("only an insert from another guide lists added rows");

        // The merged-away step is deleted like any other: it comes back with its own text.
        var restored = await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{rows[1].Id}/restore");
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync(Ed, seeded.Id)).Select(r => r.InstructionHtml).Should().Equal(rows[0].InstructionHtml + rows[1].InstructionHtml, rows[1].InstructionHtml);
    }

    [Fact]
    public async Task A_step_without_a_screenshot_takes_the_next_steps_and_the_rules_are_kept()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Merging a screenshot");
        var url = $"/api/v1/guides/{seeded.Id}/steps";
        var reordered = await Ed.SendJsonAsync(HttpMethod.Put, $"{url}/order", new { stepIds = new[] { seeded.TextStepId, seeded.ImageStepId } });
        reordered.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = await RowsAsync(Ed, seeded.Id);
        var original = await StoredAsync(seeded.ImageStepId);

        // A stale row version of either step is a conflict, and the last step has nothing to merge with.
        (await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{rows[0].Id}/merge", new { rowVersion = rows[0].RowVersion, nextRowVersion = rows[0].RowVersion }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        var last = await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{rows[1].Id}/merge", new { rowVersion = rows[1].RowVersion, nextRowVersion = rows[1].RowVersion });
        last.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await last.Content.ReadAsStringAsync(Token)).Should().Contain("There is no step after this one to merge with.");
        (await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{rows[0].Id}/merge", new { rowVersion = rows[0].RowVersion })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var merged = await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{rows[0].Id}/merge", new { rowVersion = rows[0].RowVersion, nextRowVersion = rows[1].RowVersion });
        merged.StatusCode.Should().Be(HttpStatusCode.OK, await merged.Content.ReadAsStringAsync(Token));
        var step = await StoredAsync(seeded.TextStepId);
        (step.ImageBlobKey, step.ImageWidth, step.ViewJson, step.FlattenDueUtc).Should().Be((original.ImageBlobKey, original.ImageWidth, original.ViewJson, original.FlattenDueUtc), "the screenshot comes with its layers and its review");

        // A heading is not merged.
        var heading = await app.Factory.AddSectionAsync(seeded.Id, "Afterwards", 1);
        rows = await RowsAsync(Ed, seeded.Id);
        var refused = await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{rows[0].Id}/merge", new { rowVersion = rows[0].RowVersion, nextRowVersion = rows.Single(r => r.Id == heading).RowVersion });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Token)).Should().Contain("Only two steps next to each other can be merged.");
    }

    [Fact]
    public async Task EDT09_when_both_steps_have_a_screenshot_the_merged_step_keeps_the_one_chosen()
    {
        // Step 1 with a screenshot, a copy of it with other layers, then the text-only step.
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Merging two screenshots");
        var url = $"/api/v1/guides/{seeded.Id}/steps";
        var copied = await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{seeded.ImageStepId}/duplicate");
        copied.StatusCode.Should().Be(HttpStatusCode.Created);
        var copy = (await copied.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step").GetProperty("id").GetGuid();
        await app.Factory.SetViewAsync(copy, new StepView { Highlight = new ImageRect(10, 20, 30, 40) });
        var rows = await RowsAsync(Ed, seeded.Id);
        rows.Select(r => r.Id).Should().Equal(seeded.ImageStepId, copy, seeded.TextStepId);
        var next = await StoredAsync(copy);

        // A choice that is not one is refused.
        (await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{rows[0].Id}/merge", new { rowVersion = rows[0].RowVersion, nextRowVersion = rows[1].RowVersion, keepImage = "Both" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Keeping the next step's screenshot keeps the next step, with both texts; the first is deleted.
        var merged = await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{rows[0].Id}/merge", new { rowVersion = rows[0].RowVersion, nextRowVersion = rows[1].RowVersion, keepImage = "next" });
        merged.StatusCode.Should().Be(HttpStatusCode.OK, await merged.Content.ReadAsStringAsync(Token));
        var answer = await merged.Content.ReadFromJsonAsync<JsonElement>(Token);
        answer.GetProperty("step").GetProperty("id").GetGuid().Should().Be(copy);
        answer.GetProperty("step").GetProperty("number").GetInt32().Should().Be(1);
        answer.GetProperty("step").GetProperty("instructionHtml").GetString().Should().Be(rows[0].InstructionHtml + rows[1].InstructionHtml);
        answer.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).Should().Equal(copy, seeded.TextStepId);
        var kept = await StoredAsync(copy);
        (kept.ImageBlobKey, kept.ViewJson).Should().Be((next.ImageBlobKey, next.ViewJson), "the next step keeps its screenshot as it was");
        (await StoredAsync(seeded.ImageStepId)).DeletedUtc.Should().NotBeNull();

        // Undo: the first step comes back where it was, with its own text and screenshot.
        (await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{seeded.ImageStepId}/restore")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync(Ed, seeded.Id)).Select(r => (r.Id, r.InstructionHtml)).Should().Equal(
            (seeded.ImageStepId, rows[0].InstructionHtml), (copy, rows[0].InstructionHtml + rows[1].InstructionHtml), (seeded.TextStepId, rows[2].InstructionHtml));
        (await StoredAsync(seeded.ImageStepId)).ImageBlobKey.Should().NotBeNull();
    }

    [Fact]
    public async Task A_screenshot_is_taken_off_a_step_and_its_text_stays()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Removing a screenshot");
        var rows = await RowsAsync(Ed, seeded.Id);
        var url = $"/api/v1/guides/{seeded.Id}/steps";

        (await Ed.SendJsonAsync(HttpMethod.Delete, $"{url}/{rows[0].Id}/image")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the row version is required");
        var removed = await Ed.SendJsonAsync(HttpMethod.Delete, $"{url}/{rows[0].Id}/image?rowVersion={Uri.EscapeDataString(rows[0].RowVersion)}");
        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        var step = await StoredAsync(rows[0].Id);
        (step.ImageBlobKey, step.ViewJson, step.OriginalBlobKey, step.FlattenDueUtc).Should().Be(((string?)null, (string?)null, (string?)null, (DateTime?)null));
        step.InstructionHtml.Should().Be(rows[0].InstructionHtml);
        (await app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(seeded.ImageKey, Token)).Should().BeTrue("ADR 0027: the clean-up removes files later, once nothing shows them");

        var text = await RowsAsync(Ed, seeded.Id);
        var none = await Ed.SendJsonAsync(HttpMethod.Delete, $"{url}/{text[1].Id}/image?rowVersion={Uri.EscapeDataString(text[1].RowVersion)}");
        none.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await none.Content.ReadAsStringAsync(Token)).Should().Contain("This step has no image.");
    }

    [Fact]
    public async Task Rows_of_a_readable_guide_are_copied_with_what_was_blurred_drawn_in()
    {
        // Ed's guide has a screenshot with a blurred secret and a highlight. Eve can only read it.
        var source = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Source of copies", uniqueImage: true);
        await app.Factory.AddCalloutAsync(source.Id, CalloutStyle.Tip, "Have the receipt ready.", 1);
        await app.Factory.ShareAsync(source.Id, GuideFixture.Eve, SharePermission.View);
        var eve = app.Browser(GuideFixture.Eve);
        var target = await app.Factory.CreateTextGuideAsync(GuideFixture.Eve, "Eve's guide", steps: ["Open the app", "Sign in"]);
        var targetRows = await RowsAsync(eve, target);
        var sourceRows = await RowsAsync(Ed, source.Id);

        var inserted = await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/import", new { sourceGuideId = source.Id, afterStepId = targetRows[0].Id });
        inserted.StatusCode.Should().Be(HttpStatusCode.Created, await inserted.Content.ReadAsStringAsync(Token));
        var answer = await inserted.Content.ReadFromJsonAsync<JsonElement>(Token);
        var added = answer.GetProperty("added").EnumerateArray().ToList();
        added.Select(a => a.GetProperty("kind").GetString()).Should().Equal("Step", "Callout", "Step");
        added.Select(a => a.GetProperty("instructionHtml").GetString()).Should().Equal(sourceRows.Select(r => r.InstructionHtml));
        added[1].GetProperty("calloutStyle").GetString().Should().Be("Tip");
        answer.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("number").ValueKind == JsonValueKind.Null ? 0 : s.GetProperty("number").GetInt32())
            .Should().Equal(1, 2, 0, 3, 4);
        (await RowsAsync(eve, target)).Select(r => r.Id).Should().Equal(targetRows[0].Id, added[0].GetProperty("id").GetGuid(), added[1].GetProperty("id").GetGuid(), added[2].GetProperty("id").GetGuid(), targetRows[1].Id);

        // The copy's screenshot has the secret destroyed, so editing the copy's layers cannot uncover it; the highlight
        // comes along as a layer, and no original is kept.
        var copy = await StoredAsync(added[0].GetProperty("id").GetGuid());
        copy.ImageBlobKey.Should().NotBe(source.ImageKey);
        copy.OriginalBlobKey.Should().BeNull();
        copy.FlattenDueUtc.Should().BeNull();
        var view = StepView.Parse(copy.ViewJson);
        view.Blurs.Should().BeEmpty();
        view.Redactions.Should().BeEmpty();
        view.Highlight.Should().Be(GuideData.SeededView.Highlight);
        GuideData.SecretDetail(await ReadAsync(copy.ImageBlobKey!)).Should().BeLessThan(40);
        GuideData.SecretDetail(await ReadAsync(source.ImageKey)).Should().BeGreaterThan(200, "the source keeps its own original");

        // A guide the person cannot read, or of another workspace, is not found; a choice of rows copies only those.
        var hidden = await app.Factory.CreateGuideAsync(GuideFixture.Nia, "Nia's own");
        (await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/import", new { sourceGuideId = hidden.Id })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var mallory = app.Browser(GuideFixture.Mallory);
        var theirs = await app.Factory.CreateTextGuideAsync(GuideFixture.Mallory, "Mallory's", steps: ["Look around"]);
        (await mallory.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{theirs}/steps/import", new { sourceGuideId = source.Id })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var one = await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/import", new { sourceGuideId = source.Id, stepIds = new[] { sourceRows[1].Id } });
        (await one.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("added").GetArrayLength().Should().Be(1);
        (await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/import", new { sourceGuideId = source.Id, stepIds = Array.Empty<Guid>() })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/import", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Someone who can only read the target cannot insert into it.
        (await app.Browser(GuideFixture.Vic).SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{source.Id}/steps/import", new { sourceGuideId = target })).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task EDT11_a_copy_remembers_where_it_came_from_and_only_people_who_can_read_the_source_see_its_title()
    {
        // Ed's guide, which Eve can read. Eve's guide: Nia may edit it but cannot read Ed's; Vic may only read it.
        var source = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Ordering paper", steps: ["Open the stationery shop", "Choose A4 paper"]);
        await app.Factory.ShareAsync(source, GuideFixture.Eve, SharePermission.View);
        var eve = app.Browser(GuideFixture.Eve);
        var nia = app.Browser(GuideFixture.Nia);
        var target = await app.Factory.CreateTextGuideAsync(GuideFixture.Eve, "Eve's office guide", steps: ["Sign in"]);
        await app.Factory.ShareAsync(target, GuideFixture.Nia, SharePermission.Edit);
        await app.Factory.ShareAsync(target, GuideFixture.Vic, SharePermission.View);
        var sourceRows = await RowsAsync(Ed, source);
        var written = (await RowsAsync(eve, target))[0].Id;

        var inserted = await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/import", new { sourceGuideId = source, afterStepId = written });
        inserted.StatusCode.Should().Be(HttpStatusCode.Created, await inserted.Content.ReadAsStringAsync(Token));
        var added = (await inserted.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("added").EnumerateArray().ToList();
        added.Select(CopiedFrom).Should().Equal((source, sourceRows[0].Id), (source, sourceRows[1].Id));
        var stored = await StoredAsync(added[0].GetProperty("id").GetGuid());
        (stored.SourceGuideId, stored.SourceStepId).Should().Be((source, sourceRows[0].Id));

        // Its editors get where each row came from (a row written here came from nowhere); its readers do not.
        (await GuideJsonAsync(nia, target)).GetProperty("steps").EnumerateArray().Select(CopiedFrom).Should().Equal(null, (source, sourceRows[0].Id), (source, sourceRows[1].Id));
        (await GuideJsonAsync(app.Browser(GuideFixture.Vic), target)).GetProperty("steps").EnumerateArray().Select(CopiedFrom).Should().AllSatisfy(c => c.Should().BeNull());

        // Eve's editor names the source, from which a link leads to it; Nia's never gets its title, only that it was copied.
        var (eveEditor, eveData) = await EditorAsync(eve, target);
        eveData.GetProperty("sourceTitles").GetProperty(source.ToString()).GetString().Should().Be("Ordering paper");
        var template = (AngleSharp.Html.Dom.IHtmlTemplateElement)eveEditor.QuerySelector("template#step-template")!;
        template.Content.QuerySelector(".step-source").Should().NotBeNull();
        var (niaEditor, niaData) = await EditorAsync(nia, target);
        niaData.GetProperty("sourceTitles").EnumerateObject().Should().BeEmpty();
        niaData.GetProperty("steps")[1].GetProperty("copiedFrom").GetProperty("guideId").GetGuid().Should().Be(source);
        niaEditor.DocumentElement.OuterHtml.Should().NotContain("Ordering paper");

        // A duplicate of a copy came from the same place; the guide file says where each copied entry came from.
        var duplicate = await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/{added[0].GetProperty("id").GetGuid()}/duplicate");
        duplicate.StatusCode.Should().Be(HttpStatusCode.Created);
        CopiedFrom((await duplicate.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step")).Should().Be((source, sourceRows[0].Id));
        var (_, _, native) = await Exports.ExportAsync(app.Factory, eve.Client, () => eve.RequestExportAsync(target, "Native"));
        var json = Encoding.UTF8.GetString(Exports.ZipEntries(native).Single(e => e.Key == "guide.json").Value);
        var entries = JsonDocument.Parse(json).RootElement.GetProperty("guide").GetProperty("steps").EnumerateArray().ToList();
        entries.Select(e => e.TryGetProperty("copiedFrom", out var from) ? from.GetProperty("guideId").GetGuid() : (Guid?)null).Should().Equal(null, source, source, source);
        entries[1].GetProperty("copiedFrom").GetProperty("stepId").GetGuid().Should().Be(sourceRows[0].Id);
        json.Should().NotContain("Ordering paper", "the file names no other guide");

        // Once the source is in the trash, nobody's editor names it any more.
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{source}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await EditorAsync(eve, target)).Data.GetProperty("sourceTitles").EnumerateObject().Should().BeEmpty();
    }

    [Fact]
    public async Task EDT11_in_a_folder_that_requires_approvals_a_reader_copies_and_sees_only_what_is_published()
    {
        // Two guides of Ed's in a shared folder, which Eve reads; one is published, the other a draft. Eve copies a row
        // of each before the folder requires approvals.
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var folder = await app.Factory.CreateFolderAsync(acme, await app.Factory.UserIdAsync(GuideFixture.Olive), $"Policies {Guid.NewGuid():N}"[..20]);
        var published = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Paper orders", folder.Id);
        var draft = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Secret plans", folder.Id);
        var rowVersion = (await GuideJsonAsync(Ed, published.Id)).GetProperty("rowVersion").GetString();
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{published.Id}", new { rowVersion, status = "Published" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var eve = app.Browser(GuideFixture.Eve);
        var target = await app.Factory.CreateTextGuideAsync(GuideFixture.Eve, "Eve's copies", steps: ["Sign in"]);
        foreach (var source in new[] { published, draft })
        {
            (await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/import", new { sourceGuideId = source.Id, stepIds = new[] { source.TextStepId } }))
                .StatusCode.Should().Be(HttpStatusCode.Created);
        }

        (await EditorAsync(eve, target)).Data.GetProperty("sourceTitles").EnumerateObject().Select(p => p.Value.GetString()).Should().BeEquivalentTo("Paper orders", "Secret plans");

        // The folder now requires approvals: the published guide keeps its version for readers; the draft has none.
        // Ed then renames the published one and changes its text.
        (await app.Browser(GuideFixture.Olive).SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{folder.Id}/approvals", new { requiredApprovals = 1 }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();
        rowVersion = (await GuideJsonAsync(Ed, published.Id)).GetProperty("rowVersion").GetString();
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{published.Id}", new { rowVersion, title = "Paper orders (new draft)" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var textRowVersion = (await GuideJsonAsync(Ed, published.Id)).GetProperty("steps")[1].GetProperty("rowVersion").GetString();
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{published.Id}/steps/{published.TextStepId}", new { rowVersion = textRowVersion, instructionHtml = "<p>Unpublished words.</p>" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Eve's editor gives the published title only, and nothing of the draft.
        var (page, data) = await EditorAsync(eve, target);
        data.GetProperty("sourceTitles").EnumerateObject().Select(p => (p.Name, p.Value.GetString())).Should().Equal((published.Id.ToString(), "Paper orders"));
        page.DocumentElement.OuterHtml.Should().NotContain("Secret plans").And.NotContain("new draft");

        // Eve copies what she reads: the published words, not the draft's; a guide with nothing published is not found.
        // Ed, who can edit it, copies it as it is.
        var copied = await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/import", new { sourceGuideId = published.Id, stepIds = new[] { published.TextStepId } });
        copied.StatusCode.Should().Be(HttpStatusCode.Created);
        (await copied.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("added")[0].GetProperty("instructionHtml").GetString().Should().Be("<p>Wait for the receipt to upload.</p>");
        (await eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{target}/steps/import", new { sourceGuideId = draft.Id })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var copiedByEd = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{draft.Id}/steps/import", new { sourceGuideId = published.Id, stepIds = new[] { published.TextStepId } });
        copiedByEd.StatusCode.Should().Be(HttpStatusCode.Created);
        (await copiedByEd.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("added")[0].GetProperty("instructionHtml").GetString().Should().Be("<p>Unpublished words.</p>");
    }

    private static (Guid Guide, Guid Step)? CopiedFrom(JsonElement row) =>
        row.GetProperty("copiedFrom") is { ValueKind: JsonValueKind.Object } from ? (from.GetProperty("guideId").GetGuid(), from.GetProperty("stepId").GetGuid()) : null;

    private static async Task<JsonElement> GuideJsonAsync(TestBrowser browser, Guid guideId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static async Task<(AngleSharp.Html.Dom.IHtmlDocument Page, JsonElement Data)> EditorAsync(TestBrowser browser, Guid guideId)
    {
        var page = await browser.OpenAsync($"/guides/{guideId}/edit");
        return (page, JsonDocument.Parse(page.QuerySelector("script#editor-data")!.TextContent).RootElement.Clone());
    }

    private static async Task<List<Row>> RowsAsync(TestBrowser browser, Guid guideId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("steps").EnumerateArray()
            .Select(s => new Row(s.GetProperty("id").GetGuid(), s.GetProperty("instructionHtml").GetString()!, s.GetProperty("rowVersion").GetString()!))];
    }

    private Task<Step> StoredAsync(Guid stepId) =>
        GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().IgnoreQueryFilters().SingleAsync(s => s.Id == stepId, Token));

    private async Task<byte[]> ReadAsync(string key)
    {
        await using var stream = await app.Factory.Services.GetRequiredService<IBlobStore>().OpenReadAsync(key, Token);
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy, Token);
        return copy.ToArray();
    }

    private sealed record Row(Guid Id, string InstructionHtml, string RowVersion);
}
