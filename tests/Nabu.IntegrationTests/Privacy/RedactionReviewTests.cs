using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Privacy;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Privacy;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Privacy;

/// <summary>
/// PRV-07 (ADR 0043): the end of a screenshot's redaction review. Until then what is blurred is a layer people who can
/// edit the guide may keep or remove (never add to or move, for what the detectors found); when someone finishes the
/// review, publishes the guide, or the review time passes, it is drawn into the screenshot for good, and the original
/// is kept for the workspace's Owners and Admins or not at all.
/// </summary>
public sealed class RedactionReviewTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    [Fact]
    public async Task Finishing_the_review_draws_what_is_blurred_into_the_screenshot_and_keeps_the_original_for_admins()
    {
        await SetPolicyAsync(OriginalsPolicy.KeepForAdmins);
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Finish and keep", uniqueImage: true);
        (await StepAsync(guide.ImageStepId)).FlattenDueUtc.Should().BeNull("this guide was made before reviews ended by themselves");

        var response = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/redactions/finish");
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("steps").GetInt32().Should().Be(1, "only the step with an image has something blurred");
        await app.Factory.RunJobsAsync();

        var step = await StepAsync(guide.ImageStepId);
        step.ImageBlobKey.Should().NotBe(guide.ImageKey).And.StartWith(BlobKeys.ContentFolder + "/");
        step.OriginalBlobKey.Should().Be(guide.ImageKey, "Acme keeps originals for its Owners and Admins");
        step.ImageFlattenedUtc.Should().NotBeNull();
        step.FlattenDueUtc.Should().BeNull();
        var view = StepView.Parse(step.ViewJson);
        view.Blurs.Should().BeEmpty("the blur is part of the image now");
        view.Highlight.Should().Be(GuideData.SeededView.Highlight, "the highlight and crop stay layers");
        GuideData.SecretDetail(await ReadBlobAsync(step.ImageBlobKey!)).Should().BeLessThan(10, "the stored image no longer holds the secret");
        GuideData.SecretDetail(await ReadBlobAsync(step.OriginalBlobKey!)).Should().BeGreaterThan(200, "the original is kept as it was");
        (await app.Factory.EventsAsync("redaction.review_finished")).Should().ContainSingle(e => e.Contains(guide.Id.ToString())).Which.Should().Contain("\"steps\":1");

        // Ada (an Admin) still opens the original; Ed, who edits the guide, cannot.
        var original = $"/guides/{guide.Id}/steps/{guide.ImageStepId}/original";
        var opened = await app.Browser(GuideFixture.Ada).GetAsync(original);
        opened.StatusCode.Should().Be(HttpStatusCode.Redirect);
        GuideData.SecretDetail(await (await app.Browser(GuideFixture.Ada).GetAsync(TestBrowser.Location(opened))).Content.ReadAsByteArrayAsync(Ct)).Should().BeGreaterThan(200);
        (await Ed.GetAsync(original)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Nothing is left to review, so finishing again does nothing.
        (await (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/redactions/finish")).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("steps").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task A_workspace_that_keeps_no_originals_lets_the_screenshot_go()
    {
        await SetPolicyAsync(OriginalsPolicy.KeepNone);
        try
        {
            var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Finish and forget", uniqueImage: true);
            (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/redactions/finish")).StatusCode.Should().Be(HttpStatusCode.Accepted);
            await app.Factory.RunJobsAsync();

            var step = await StepAsync(guide.ImageStepId);
            step.OriginalBlobKey.Should().BeNull();
            step.ImageBlobKey.Should().NotBe(guide.ImageKey);
            (await app.Browser(GuideFixture.Ada).GetAsync($"/guides/{guide.Id}/steps/{guide.ImageStepId}/original")).StatusCode.Should().Be(HttpStatusCode.NotFound, "there is no original any more");

            // The storage clean-up deletes the original once nothing has shown it for a day (ADR 0027).
            var now = DateTime.UtcNow;
            await app.Factory.SweepImagesAsync(now);
            await app.Factory.SweepImagesAsync(now.AddDays(2));
            (await BlobExistsAsync(guide.ImageKey)).Should().BeFalse();
            (await BlobExistsAsync(step.ImageBlobKey!)).Should().BeTrue();
        }
        finally
        {
            await SetPolicyAsync(OriginalsPolicy.KeepForAdmins);
        }
    }

    [Fact]
    public async Task Publishing_a_guide_ends_the_review_of_its_screenshots()
    {
        await SetPolicyAsync(OriginalsPolicy.KeepForAdmins);
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Publish and flatten", uniqueImage: true);
        var current = await (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion = current.GetProperty("rowVersion").GetString(), status = "Published" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await app.Factory.RunJobsAsync();

        var step = await StepAsync(guide.ImageStepId);
        StepView.Parse(step.ViewJson).Blurs.Should().BeEmpty();
        step.OriginalBlobKey.Should().Be(guide.ImageKey);
        (await app.Factory.EventsAsync("redaction.review_finished")).Should().NotContain(e => e.Contains(guide.Id.ToString()), "publishing is audited on its own");
    }

    [Fact]
    public async Task Screenshots_are_flattened_once_their_review_time_has_passed()
    {
        await SetPolicyAsync(OriginalsPolicy.KeepForAdmins);
        var due = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Review over", uniqueImage: true);
        var later = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Review going on", uniqueImage: true);
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            await db.Steps.Where(s => s.Id == due.ImageStepId).ExecuteUpdateAsync(set => set.SetProperty(s => s.FlattenDueUtc, DateTime.UtcNow.AddMinutes(-1)), Ct);
            await db.Steps.Where(s => s.Id == later.ImageStepId).ExecuteUpdateAsync(set => set.SetProperty(s => s.FlattenDueUtc, DateTime.UtcNow.AddDays(3)), Ct);
        });

        await RunReviewTaskAsync();
        await app.Factory.RunJobsAsync();

        StepView.Parse((await StepAsync(due.ImageStepId)).ViewJson).Blurs.Should().BeEmpty();
        var waiting = await StepAsync(later.ImageStepId);
        StepView.Parse(waiting.ViewJson).Blurs.Should().ContainSingle("its review is still going on");
        waiting.ImageBlobKey.Should().Be(later.ImageKey);
    }

    [Fact]
    public async Task People_can_keep_or_remove_what_was_detected_but_never_add_or_move_it()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Review choices", uniqueImage: true);
        var email = new Redaction(Guid.NewGuid(), new ImageRect(10, 200, 120, 20), RedactionKind.Email);
        var card = new Redaction(Guid.NewGuid(), new ImageRect(150, 200, 160, 20), RedactionKind.CardNumber);
        await app.Factory.SetViewAsync(guide.ImageStepId, GuideData.SeededView with { Redactions = [email, card] });
        var step = await StepAsync(guide.ImageStepId);

        // Ed keeps the email address (moving it, which does not count), leaves out the card number, and adds a region.
        var view = new
        {
            highlight = GuideData.SeededView.Highlight,
            blurs = GuideData.SeededView.Blurs,
            redactions = new object[]
            {
                new { id = email.Id, box = new { x = 0, y = 0, width = 5, height = 5 }, kind = "Email", kept = true },
                new { id = Guid.NewGuid(), box = new { x = 300, y = 10, width = 50, height = 20 }, kind = "Phone", kept = true },
            },
        };
        var saved = await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}/steps/{guide.ImageStepId}", new { rowVersion = Convert.ToBase64String(step.RowVersion), view });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        var redactions = StepView.Parse((await StepAsync(guide.ImageStepId)).ViewJson).Redactions;
        redactions.Should().ContainSingle().Which.Should().Be(email with { Kept = true }, "only the server places detected regions");
        (await StepAsync(guide.ImageStepId)).FlattenDueUtc.Should().BeCloseTo(DateTime.UtcNow.AddDays(Core.Workspaces.Workspace.DefaultRedactionReviewDays), TimeSpan.FromMinutes(5), "a review starts once something is blurred");
    }

    [Fact]
    public async Task Stopping_keeping_originals_deletes_those_kept_and_starts_the_review_of_older_screenshots()
    {
        await SetPolicyAsync(OriginalsPolicy.KeepForAdmins);
        var flattened = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Original kept", uniqueImage: true);
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{flattened.Id}/redactions/finish")).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
        (await StepAsync(flattened.ImageStepId)).OriginalBlobKey.Should().Be(flattened.ImageKey);
        var older = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Blurred long ago", uniqueImage: true);

        try
        {
            await using (var scope = app.Factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
                var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
                await db.Workspaces.Where(w => w.Id == acme).ExecuteUpdateAsync(set => set.SetProperty(w => w.OriginalsPolicy, OriginalsPolicy.KeepNone), Ct);
                var kept = await db.Steps.IgnoreQueryFilters().CountAsync(s => s.OriginalBlobKey != null, Ct);
                kept.Should().BePositive();
                (await scope.ServiceProvider.GetRequiredService<RedactionReviewService>().ApplyOriginalsPolicyAsync(acme, OriginalsPolicy.KeepNone, Ct)).Should().Be(kept);
                await db.SaveChangesAsync(Ct);
            }

            await app.Factory.RunJobsAsync();
            (await StepAsync(flattened.ImageStepId)).OriginalBlobKey.Should().BeNull("the workspace keeps no originals now");
            (await StepAsync(older.ImageStepId)).FlattenDueUtc.Should().BeCloseTo(DateTime.UtcNow.AddDays(Core.Workspaces.Workspace.DefaultRedactionReviewDays), TimeSpan.FromMinutes(5));
            (await StepAsync(older.ImageStepId)).ImageBlobKey.Should().Be(older.ImageKey, "it can still be reviewed until then");
        }
        finally
        {
            await SetPolicyAsync(OriginalsPolicy.KeepForAdmins);
        }
    }

    [Fact]
    public async Task Review_all_lists_what_waits_in_a_guide_and_keeps_or_removes_it_as_the_editor_does()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Review all of it", uniqueImage: true);
        var email = new Redaction(Guid.NewGuid(), new ImageRect(10, 200, 120, 20), RedactionKind.Email);
        var card = new Redaction(Guid.NewGuid(), new ImageRect(150, 200, 160, 20), RedactionKind.CardNumber);
        var phone = new Redaction(Guid.NewGuid(), new ImageRect(10, 240, 120, 20), RedactionKind.Phone);
        await app.Factory.SetViewAsync(guide.ImageStepId, GuideData.SeededView with { Redactions = [email, card, phone] });
        var url = $"/guides/{guide.Id}/redactions";
        var card0 = $"#review-{guide.ImageStepId}";

        // The editor links to it; the page shows the screenshot as editors see it, with each area outlined and listed.
        (await Ed.OpenAsync($"/guides/{guide.Id}/edit")).QuerySelector("#review-all")!.GetAttribute("href").Should().Be(url);
        var item = (await Ed.OpenAsync(url)).QuerySelector(card0)!;
        item.QuerySelectorAll(".redaction-review-region").Select(r => r.GetAttribute("data-region-id")).Should().Equal(email.Id.ToString(), card.Id.ToString(), phone.Id.ToString());
        item.QuerySelectorAll("svg .redaction-review-box").Should().HaveCount(3);
        item.QuerySelector("img")!.GetAttribute("src").Should().StartWith($"/guides/{guide.Id}/steps/{guide.ImageStepId}/editable?v=");
        item.TextContent.Should().Contain("Email address").And.Contain("Card number").And.Contain("Phone number").And.Contain("Keep all 3 blurred");
        item.QuerySelector("a[href$='/original']").Should().BeNull("only Owners and Admins may see the screenshot without blurs");

        // Keep the email address, then remove the card number: each time the page comes back to the screenshot.
        var kept = await Ed.SubmitAsync($"{card0} [data-region-id='{email.Id}'] form", new Dictionary<string, string?> { ["Keep"] = email.Id.ToString() });
        TestBrowser.Location(kept).Should().Be($"{url}#review-{guide.ImageStepId}");
        await Ed.OpenAsync(url);
        await Ed.SubmitAsync($"{card0} [data-region-id='{card.Id}'] form", new Dictionary<string, string?> { ["Remove"] = card.Id.ToString() });
        var step = await StepAsync(guide.ImageStepId);
        StepView.Parse(step.ViewJson).Redactions.Should().Equal(email with { Kept = true }, phone);
        step.FlattenDueUtc.Should().NotBeNull("a review starts, as when the editor keeps or removes an area");
        (await app.Factory.EventsAsync("step.edited")).Should().Contain(e => e.Contains(guide.ImageStepId.ToString()));

        // A decision on a screenshot that changed after the page was shown is not applied.
        var page = await Ed.OpenAsync(url);
        await app.Factory.SetViewAsync(guide.ImageStepId, StepView.Parse(step.ViewJson) with { Blurs = [new ImageRect(1, 1, 10, 10)] });
        var stale = await Ed.SubmitAsync($"{card0} [data-region-id='{phone.Id}'] form", new Dictionary<string, string?> { ["Remove"] = phone.Id.ToString() });
        TestBrowser.Location(stale).Should().Be($"{url}#review-{guide.ImageStepId}");
        StepView.Parse((await StepAsync(guide.ImageStepId)).ViewJson).Redactions.Should().Contain(phone, "someone changed the screenshot first");
        (await Ed.OpenAsync(url)).QuerySelector(".alert-danger")!.TextContent.Should().Contain("changed that screenshot meanwhile");

        // Keep all listed, then Finish review: what is blurred becomes part of the screenshot.
        (await Ed.SubmitAsync("#review-summary form")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        StepView.Parse((await StepAsync(guide.ImageStepId)).ViewJson).PendingRedactions.Should().Be(0);
        page = await Ed.OpenAsync(url);
        page.QuerySelector("#review-empty").Should().NotBeNull();
        (await Ed.SubmitAsync("#finish-review-section form")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        await app.Factory.RunJobsAsync();
        step = await StepAsync(guide.ImageStepId);
        StepView.Parse(step.ViewJson).Redactions.Should().BeEmpty("they are drawn into the screenshot now");
        step.ImageFlattenedUtc.Should().NotBeNull();

        // People who cannot edit the guide do not reach the page.
        (await app.Browser(GuideFixture.Vic).GetAsync(url)).StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Admins_review_what_waits_in_every_guide_of_the_workspace_in_one_list()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Review across the workspace", uniqueImage: true);
        var email = new Redaction(Guid.NewGuid(), new ImageRect(10, 200, 120, 20), RedactionKind.Email);
        var iban = new Redaction(Guid.NewGuid(), new ImageRect(150, 200, 160, 20), RedactionKind.Iban);
        await app.Factory.SetViewAsync(guide.ImageStepId, GuideData.SeededView with { Redactions = [email, iban] });
        var ada = app.Browser(GuideFixture.Ada);
        const string url = "/w/acme/redaction/review";

        (await ada.OpenAsync("/w/acme/redaction")).QuerySelector("#review-all-link")!.GetAttribute("href").Should().Be(url);
        var item = (await ada.OpenAsync(url)).QuerySelector($"#review-{guide.ImageStepId}")!;
        item.QuerySelector($"a[href='/guides/{guide.Id}/redactions']")!.TextContent.Should().Be("Review across the workspace", "the list names each guide");
        item.QuerySelector("a[href$='/original']")!.GetAttribute("href").Should().Be($"/guides/{guide.Id}/steps/{guide.ImageStepId}/original");

        await ada.SubmitAsync($"#review-{guide.ImageStepId} [data-region-id='{iban.Id}'] form", new Dictionary<string, string?> { ["Remove"] = iban.Id.ToString() });
        await ada.OpenAsync(url);
        var kept = await ada.SubmitAsync($"#review-{guide.ImageStepId} [data-region-id='{email.Id}'] form", new Dictionary<string, string?> { ["Keep"] = email.Id.ToString() });
        TestBrowser.Location(kept).Should().StartWith(url + "#review-", "with nothing left to review there, the page goes on to the next screenshot");
        StepView.Parse((await StepAsync(guide.ImageStepId)).ViewJson).Redactions.Should().Equal(email with { Kept = true });
        (await ada.OpenAsync(url)).QuerySelector($"#review-{guide.ImageStepId}").Should().BeNull("nothing in it waits any more");

        // The workspace's list is for its Owners and Admins only.
        (await Ed.GetAsync(url)).StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    private Task SetPolicyAsync(OriginalsPolicy policy) =>
        GuideData.ExecuteAsync(app.Factory, db => db.Workspaces.Where(w => w.Name == GuideFixture.Acme).ExecuteUpdateAsync(set => set.SetProperty(w => w.OriginalsPolicy, policy), Ct));

    private Task<Step> StepAsync(Guid stepId) =>
        GuideData.QueryAsync(app.Factory, db => db.Steps.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == stepId, Ct));

    private async Task RunReviewTaskAsync()
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<RedactionReviewTask>().Single().RunAsync(Ct);
    }

    private async Task<byte[]> ReadBlobAsync(string key)
    {
        await using var stream = await app.Factory.Services.GetRequiredService<IBlobStore>().OpenReadAsync(key, Ct);
        stream.Should().NotBeNull();
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }

    private Task<bool> BlobExistsAsync(string key) => app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(key, Ct);
}
