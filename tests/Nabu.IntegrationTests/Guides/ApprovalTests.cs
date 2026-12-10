using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Core.Guides;
using Nabu.Core.Notifications;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Media;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// COL-04 (ADR 0058), v1.0 acceptance criterion 5: in a folder requiring two approvals, readers keep seeing the
/// published version while the draft is reviewed, and the second approval publishes it. Readers get the published
/// version (with what was blurred drawn in) on every path: the viewer, the API, step images, share links, exports and
/// the library; the guide as it is now stays with the people who can edit it.
/// </summary>
public sealed class ApprovalTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    private TestBrowser Eve => app.Browser(GuideFixture.Eve);

    private TestBrowser Ada => app.Browser(GuideFixture.Ada);

    private TestBrowser Vic => app.Browser(GuideFixture.Vic);

    private TestBrowser Nia => app.Browser(GuideFixture.Nia);

    [Fact]
    public async Task In_a_folder_requiring_two_approvals_readers_keep_the_published_version_until_the_second_approval_publishes_the_new_one()
    {
        var (folder, guide) = await HandbookGuideAsync("Two approvals", required: 2);

        // Not approved yet: readers have nothing to read, and the guide is not in their library.
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PageAsync(Vic, $"/guides/{guide.Id}")).Should().Contain("Not published yet").And.NotContain("Click <strong>New expense</strong>");
        (await LibraryIdsAsync(Vic, folder)).Should().NotContain(guide.Id);
        (await LibraryIdsAsync(Ed, folder)).Should().Contain(guide.Id, "people who can edit it see it");

        // Ed sends it to Eve and Ada; each must be able to edit the guide, and there must be two of them.
        var url = $"/api/v1/guides/{guide.Id}/reviews";
        var eve = await app.Factory.UserIdAsync(GuideFixture.Eve);
        var ada = await app.Factory.UserIdAsync(GuideFixture.Ada);
        var vic = await app.Factory.UserIdAsync(GuideFixture.Vic);
        await RefusedAsync(Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { eve } }), "Choose at least 2 reviewers.");
        await RefusedAsync(Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { eve, vic } }), "vic cannot edit this guide, so cannot review it.");
        await RefusedAsync(Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { eve, await app.Factory.UserIdAsync(GuideFixture.Ed) } }), "You cannot review your own request.");
        var sent = await RequestAsync(guide.Id, "Please check the first step.", eve, ada);
        sent.GetProperty("status").GetString().Should().Be("InReview");

        // One approval is not enough: readers still have nothing.
        var state = await StateAsync(Ed, guide.Id);
        var review = state.GetProperty("open");
        (review.GetProperty("versionNumber").GetInt32(), review.GetProperty("requiredApprovals").GetInt32(), review.GetProperty("message").GetString())
            .Should().Be((1, 2, "Please check the first step."));
        (await DecideAsync(Eve, guide.Id, review, "approve")).GetProperty("published").GetBoolean().Should().BeFalse();
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The second approval publishes the version under review.
        var second = await DecideAsync(Ada, guide.Id, review, "approve", "Looks right.");
        (second.GetProperty("published").GetBoolean(), second.GetProperty("status").GetString()).Should().Be((true, "Published"));
        (await ReaderTextAsync(Vic, guide.Id)).Should().Be("Click New expense");
        (await LibraryIdsAsync(Vic, folder)).Should().Contain(guide.Id);

        // Ed changes the guide and sends it again: while it is reviewed, readers keep the published version.
        await EditAsync(Ed, guide.Id, guide.ImageStepId, "<p>Click <strong>New claim</strong></p>");
        await RenameAsync(Ed, guide.Id, "Two approvals, revised");
        (await ReaderTextAsync(Vic, guide.Id)).Should().Be("Click New expense");
        (await ReaderTitleAsync(Vic, guide.Id)).Should().Be("Two approvals");
        (await ReaderTextAsync(Ed, guide.Id)).Should().Be("Click New claim", "people who can edit it see the guide as it is");
        await RequestAsync(guide.Id, null, eve, ada);
        review = (await StateAsync(Ed, guide.Id)).GetProperty("open");
        await DecideAsync(Ada, guide.Id, review, "approve");
        (await ReaderTextAsync(Vic, guide.Id)).Should().Be("Click New expense");
        (await PageAsync(Vic, $"/guides/{guide.Id}")).Should().Contain("New expense").And.NotContain("New claim");

        // The second approval publishes it; readers get the new version.
        (await DecideAsync(Eve, guide.Id, review, "approve")).GetProperty("published").GetBoolean().Should().BeTrue();
        (await ReaderTextAsync(Vic, guide.Id)).Should().Be("Click New claim");
        (await ReaderTitleAsync(Vic, guide.Id)).Should().Be("Two approvals, revised");
        state = await StateAsync(Ed, guide.Id);
        state.GetProperty("publishedNumber").GetInt32().Should().Be(review.GetProperty("versionNumber").GetInt32());
        state.GetProperty("open").ValueKind.Should().Be(JsonValueKind.Null);
        state.GetProperty("lastClosed").GetProperty("state").GetString().Should().Be("Approved");

        // Audited, and the people involved were told.
        await app.Factory.RunJobsAsync();
        (await app.Factory.EventsAsync("guide.review_requested")).Count(e => e.Contains(guide.Id.ToString())).Should().Be(2);
        (await app.Factory.EventsAsync("guide.review_decided")).Count(e => e.Contains(guide.Id.ToString())).Should().Be(4);
        var told = await GuideData.QueryAsync(app.Factory, db => db.Notifications.AsNoTracking().Where(n => n.ItemId == guide.Id).Select(n => new { n.UserId, n.Type }).ToListAsync(Token));
        told.Where(n => n.Type == NotificationTypes.ReviewRequested).Select(n => n.UserId).Should().BeEquivalentTo([eve, ada, eve, ada]);
        told.Count(n => n.Type == NotificationTypes.ReviewApproved && n.UserId == guide.OwnerId).Should().Be(4);
    }

    [Fact]
    public async Task A_request_for_changes_closes_the_review_and_a_closed_review_takes_no_more_decisions()
    {
        var (_, guide) = await HandbookGuideAsync("Changes asked for", required: 1);
        var eve = await app.Factory.UserIdAsync(GuideFixture.Eve);
        var ada = await app.Factory.UserIdAsync(GuideFixture.Ada);
        await RequestAsync(guide.Id, null, eve, ada);
        var review = (await StateAsync(Ed, guide.Id)).GetProperty("open");

        // Only the people named decide; readers and people without access get nothing.
        await RefusedAsync(app.Browser(GuideFixture.Olive).SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/reviews/{review.GetProperty("id").GetGuid()}/approve", new { }), "You were not asked to review this version.");
        (await Vic.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/reviews/{review.GetProperty("id").GetGuid()}/approve", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Browser(GuideFixture.Nia).SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}/reviews/current", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "Nia can only read it");
        (await app.Browser(GuideFixture.Mallory).SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}/reviews/current", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // COL-04: "reject with a comment". Asking for changes without saying what should change is refused, on the
        // comment field, and changes nothing; a blank comment is no comment.
        var changesUrl = $"/api/v1/guides/{guide.Id}/reviews/{review.GetProperty("id").GetGuid()}/request-changes";
        foreach (var body in new object[] { new { }, new { comment = (string?)null }, new { comment = "   " } })
        {
            var refused = await Eve.SendJsonAsync(HttpMethod.Post, changesUrl, body);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Token);
            problem.GetProperty("errors").GetProperty("comment")[0].GetString().Should().Be("Say what should change before you ask for changes.");
        }

        (await StateAsync(Ed, guide.Id)).GetProperty("open").GetProperty("id").GetGuid().Should().Be(review.GetProperty("id").GetGuid(), "the review is still open");
        var changes = await DecideAsync(Eve, guide.Id, review, "request-changes", "Step 2 is missing a screenshot.");
        (changes.GetProperty("published").GetBoolean(), changes.GetProperty("status").GetString()).Should().Be((false, "Draft"));
        var closed = await Ada.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/reviews/{review.GetProperty("id").GetGuid()}/approve", new { });
        closed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await closed.Content.ReadAsStringAsync(Token)).Should().Contain("This review is closed.");
        var state = await StateAsync(Ed, guide.Id);
        state.GetProperty("lastClosed").GetProperty("state").GetString().Should().Be("ChangesRequested");
        state.GetProperty("lastClosed").GetProperty("reviewers").EnumerateArray().Single(r => r.GetProperty("userId").GetGuid() == eve)
            .GetProperty("comment").GetString().Should().Be("Step 2 is missing a screenshot.");
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound, "nothing was published");

        // A new request replaces an open one; a withdrawn one goes back to Draft.
        await RequestAsync(guide.Id, null, eve);
        var first = (await StateAsync(Ed, guide.Id)).GetProperty("open").GetProperty("id").GetGuid();
        await RequestAsync(guide.Id, null, ada);
        var replacing = (await StateAsync(Ed, guide.Id)).GetProperty("open");
        replacing.GetProperty("id").GetGuid().Should().NotBe(first);
        (await GuideData.QueryAsync(app.Factory, db => db.GuideReviews.SingleAsync(r => r.Id == first, Token))).State.Should().Be(GuideReviewState.Superseded);
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/reviews/{first}/withdraw")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var withdrawn = await Eve.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/reviews/{replacing.GetProperty("id").GetGuid()}/withdraw");
        withdrawn.StatusCode.Should().Be(HttpStatusCode.OK);
        (await withdrawn.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("status").GetString().Should().Be("Draft");
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/reviews/{Guid.NewGuid()}/withdraw")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The candidates are the people who can edit the guide, not the person asking.
        var candidates = await (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}/reviews/candidates", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Token);
        candidates.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().Contain([eve, ada]).And.NotContain([await app.Factory.UserIdAsync(GuideFixture.Vic), guide.OwnerId]);
    }

    [Fact]
    public async Task Readers_get_the_published_version_with_its_blurs_drawn_in_on_every_path_and_never_the_guide_as_it_is()
    {
        var (folder, guide) = await HandbookGuideAsync("Every path", required: 1);
        var eve = await app.Factory.UserIdAsync(GuideFixture.Eve);
        await RequestAsync(guide.Id, null, eve);
        await DecideAsync(Eve, guide.Id, (await StateAsync(Ed, guide.Id)).GetProperty("open"), "approve");
        await EditAsync(Ed, guide.Id, guide.ImageStepId, "<p>Draft words only</p>");
        await RenameAsync(Ed, guide.Id, "Draft title");

        // The published screenshot has the blurred secret drawn in: a file of its own, not the guide's.
        var published = await GuideData.QueryAsync(app.Factory, async db =>
        {
            var number = await db.Guides.Where(g => g.Id == guide.Id).Select(g => g.PublishedVersionNumber).SingleAsync(Token);
            var data = await db.GuideVersions.Where(v => v.GuideId == guide.Id && v.Number == number).Select(v => v.Snapshot).SingleAsync(Token);
            return GuideSnapshots.Read(data);
        });
        var image = published.Rows[0].Image!;
        image.Key.Should().NotBe(guide.ImageKey);
        StepView.Parse(image.ViewJson).Blurs.Should().BeEmpty();
        GuideData.SecretDetail(await ReadAsync(image.Key)).Should().BeLessThan(10);

        // The viewer page and the API.
        var page = await (await Vic.GetAsync($"/guides/{guide.Id}")).Content.ReadAsStringAsync(Token);
        page.Should().Contain("Every path").And.Contain("New expense").And.NotContain("Draft words only").And.NotContain("Draft title");
        (await ReaderTextAsync(Vic, guide.Id)).Should().Be("Click New expense");

        // Step images: the page's and the API's, as the published version shows them.
        var shown = await Vic.GetAsync($"/guides/{guide.Id}/steps/{guide.ImageStepId}/image");
        shown.StatusCode.Should().Be(HttpStatusCode.Redirect);
        GuideData.SecretDetail(await (await Vic.GetAsync(TestBrowser.Location(shown))).Content.ReadAsByteArrayAsync(Token)).Should().BeLessThan(10);
        (await Vic.GetAsync($"/api/v1/guides/{guide.Id}/steps/{guide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Vic.GetAsync($"/guides/{guide.Id}/thumbnail")).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // A rendition of the guide as it is now is not served to a reader, even with a URL signed for them.
        await app.Factory.FlattenedUrlAsync(guide.ImageStepId, MediaAudience.ForUser(await app.Factory.UserIdAsync(GuideFixture.Ed)));
        var draftKey = await GuideData.QueryAsync(app.Factory, db => (from s in db.Steps
                                                                     join r in db.ImageRenditions on s.ImageSourceHash equals r.SourceHash
                                                                     where s.Id == guide.ImageStepId
                                                                     select r.BlobKey).FirstAsync(Token));
        (await Vic.GetAsync(app.Factory.Sign(draftKey, MediaAudience.ForUser(await app.Factory.UserIdAsync(GuideFixture.Vic)), guide.Id))).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await Ed.GetAsync(app.Factory.Sign(draftKey, MediaAudience.ForUser(await app.Factory.UserIdAsync(GuideFixture.Ed)), guide.Id))).StatusCode
            .Should().Be(HttpStatusCode.OK, "people who can edit it get the guide as it is");

        // A share link shows the published version.
        var link = await (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" })).Content.ReadFromJsonAsync<JsonElement>(Token);
        var token = link.GetProperty("url").GetString()!.Split('/')[^1];
        using var anonymous = new TestBrowser(app.Factory);
        var shared = await anonymous.GetAsync($"/s/{token}");
        shared.StatusCode.Should().Be(HttpStatusCode.OK);
        (await shared.Content.ReadAsStringAsync(Token)).Should().Contain("New expense").And.NotContain("Draft words only");
        (await anonymous.GetAsync($"/s/{token}/steps/{guide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // A reader's export is of the published version; an editor's of the guide as it is.
        var (_, _, readerFile) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestExportAsync(guide.Id, "Markdown"));
        var readerMarkdown = Encoding.UTF8.GetString(Exports.ZipEntries(readerFile).Single(e => e.Key.EndsWith(".md", StringComparison.Ordinal)).Value);
        readerMarkdown.Should().Contain("New expense").And.NotContain("Draft words only");
        var (_, _, editorFile) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestExportAsync(guide.Id, "Markdown"));
        Encoding.UTF8.GetString(Exports.ZipEntries(editorFile).Single(e => e.Key.EndsWith(".md", StringComparison.Ordinal)).Value).Should().Contain("Draft words only");

        // The library shows readers the published title.
        var items = await LibraryAsync(Vic, folder);
        items.Single(i => i.GetProperty("id").GetGuid() == guide.Id).GetProperty("title").GetString().Should().Be("Every path");
    }

    [Fact]
    public async Task SHR06_an_embed_shows_the_published_version_and_nothing_before_the_first_approval_COL_04()
    {
        var (_, guide) = await HandbookGuideAsync("Embedded once approved", required: 1);
        var link = await (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" })).Content.ReadFromJsonAsync<JsonElement>(Token);
        var token = link.GetProperty("url").GetString()!.Split('/')[^1];
        new Uri(link.GetProperty("embedUrl").GetString()!).AbsolutePath.Should().Be($"/embed/{token}");
        using var site = new TestBrowser(app.Factory);

        // Never approved: for the embed, as for the link's own page, the guide does not exist (ADR 0058).
        (await site.GetAsync($"/embed/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await site.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Approved, then changed: the embed shows the version approved, never the draft.
        await RequestAsync(guide.Id, null, await app.Factory.UserIdAsync(GuideFixture.Eve));
        (await DecideAsync(Eve, guide.Id, (await StateAsync(Ed, guide.Id)).GetProperty("open"), "approve")).GetProperty("published").GetBoolean().Should().BeTrue();
        await EditAsync(Ed, guide.Id, guide.ImageStepId, "<p>Click <strong>New claim</strong></p>");
        await RenameAsync(Ed, guide.Id, "Embedded, draft title");
        (await ReaderTextAsync(Ed, guide.Id)).Should().Be("Click New claim", "the draft has changed");

        var embed = await site.OpenAsync($"/embed/{token}");
        embed.QuerySelector("#embed-unavailable").Should().BeNull();
        embed.Title.Should().StartWith("Embedded once approved");
        embed.DocumentElement.OuterHtml.Should().Contain("New expense").And.NotContain("New claim").And.NotContain("draft title");
    }

    [Fact]
    public async Task A_folder_requires_approvals_for_everything_below_it_and_guides_readers_could_see_stay_as_they_were()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var olive = await app.Factory.UserIdAsync(GuideFixture.Olive);
        var parent = await app.Factory.CreateFolderAsync(acme, olive, "Policies");
        var child = await app.Factory.CreateFolderAsync(acme, olive, "Travel", parent);
        var published = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Already published", child.Id);
        var draft = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Still a draft", child.Id);
        await GuideData.ExecuteAsync(app.Factory, db => db.Guides.Where(g => g.Id == published.Id).ExecuteUpdateAsync(set => set.SetProperty(g => g.Status, GuideStatus.Published), Token));

        // Only someone who manages the folder sets it; within limits; not on a personal space.
        await RefusedAsync(Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{parent.Id}/approvals", new { requiredApprovals = 2 }), "You need Manage access to this folder to change what it requires.");
        var olivesBrowser = app.Browser(GuideFixture.Olive);
        (await olivesBrowser.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{parent.Id}/approvals", new { requiredApprovals = 11 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var personal = await GuideData.QueryAsync(app.Factory, db => db.Folders.Where(f => f.Kind == Nabu.Core.Permissions.FolderKind.Personal).Select(f => f.Id).FirstAsync(Token));
        (await olivesBrowser.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{personal}/approvals", new { requiredApprovals = 1 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // The parent requires 2; a folder below asking for 1 still needs 2.
        (await olivesBrowser.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{child.Id}/approvals", new { requiredApprovals = 1 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await olivesBrowser.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{parent.Id}/approvals", new { requiredApprovals = 2 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await StateAsync(Ed, draft.Id)).GetProperty("requiredApprovals").GetInt32().Should().Be(2);
        var tree = await (await olivesBrowser.SendJsonAsync(HttpMethod.Get, "/api/v1/folders", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Token);
        tree.EnumerateArray().Single(f => f.GetProperty("id").GetGuid() == parent.Id).GetProperty("requiredApprovals").GetInt32().Should().Be(2);
        await app.Factory.RunJobsAsync();
        (await app.Factory.EventsAsync("folder.approvals_changed")).Count(e => e.Contains(parent.Id.ToString())).Should().Be(1);

        // The child required approvals first, so its guides were not kept as they were: readers lose the draft, and
        // the published guide keeps what readers saw only where approvals started with this change.
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{draft.Id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var elsewhere = await app.Factory.CreateFolderAsync(acme, olive, "Handbooks");
        var kept = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Readers could see this", elsewhere.Id);
        await GuideData.ExecuteAsync(app.Factory, db => db.Guides.Where(g => g.Id == kept.Id).ExecuteUpdateAsync(set => set.SetProperty(g => g.Status, GuideStatus.Published), Token));
        (await olivesBrowser.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{elsewhere.Id}/approvals", new { requiredApprovals = 1 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();
        (await ReaderTextAsync(Vic, kept.Id)).Should().Be("Click New expense", "a guide readers could see stays as they saw it");
        (await GuideData.QueryAsync(app.Factory, db => db.GuideVersions.Where(v => v.GuideId == kept.Id).Select(v => v.Kind).SingleAsync(Token))).Should().Be(GuideVersionKind.Published);
        (await GuideData.QueryAsync(app.Factory, db => db.Database.SqlQuery<string>($"SELECT [SearchText] AS [Value] FROM [GuidePublishedSearchTexts] WHERE [GuideId] = {kept.Id}").SingleAsync(Token)))
            .Should().Contain("Click New expense", "its readers search the version they keep (ADR 0058, amended 2026-12-10)");

        // With approvals, a guide is published through a review; going back to Draft takes it from readers.
        var current = await GuideAsync(Ed, kept.Id);
        await RefusedAsync(
            Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{kept.Id}", new { rowVersion = current.GetProperty("rowVersion").GetString(), status = "InReview" }),
            "This guide's folder requires approvals: send the guide for review to publish it.");
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{kept.Id}", new { rowVersion = current.GetProperty("rowVersion").GetString(), status = "Draft" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{kept.Id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Without approvals, readers read the guide as it is again.
        (await olivesBrowser.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{elsewhere.Id}/approvals", new { requiredApprovals = 0 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReaderTextAsync(Vic, kept.Id)).Should().Be("Click New expense");
        await RefusedAsync(Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{kept.Id}/reviews", new { reviewerIds = new[] { await app.Factory.UserIdAsync(GuideFixture.Eve) } }),
            "This guide's folder does not require approvals: set its status to Published instead.");
    }

    [Fact]
    public async Task SHR10_print_gives_readers_the_published_version_and_nothing_before_one_is_published_ADR_0080()
    {
        var (_, guide) = await HandbookGuideAsync("Printed once approved", required: 1);
        var print = $"/guides/{guide.Id}/print";

        // Never published: readers have nothing to print; people who can edit it print the guide as it is.
        (await Vic.GetAsync(print)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PageAsync(Ed, print)).Should().Contain("New expense");

        // Approved, then changed: readers print the published version, editors the guide as it is.
        await RequestAsync(guide.Id, null, await app.Factory.UserIdAsync(GuideFixture.Eve));
        (await DecideAsync(Eve, guide.Id, (await StateAsync(Ed, guide.Id)).GetProperty("open"), "approve")).GetProperty("published").GetBoolean().Should().BeTrue();
        await EditAsync(Ed, guide.Id, guide.ImageStepId, "<p>Click <strong>New claim</strong></p>");
        (await PageAsync(Vic, print)).Should().Contain("New expense").And.NotContain("New claim");
        (await PageAsync(Ed, print)).Should().Contain("New claim");
    }

    [Fact]
    public async Task Readers_find_a_guide_by_the_words_of_its_published_version_and_its_editors_by_its_draft_COL_04()
    {
        var (_, guide) = await HandbookGuideAsync("Ptarmigan checklist", required: 1);
        await EditAsync(Ed, guide.Id, guide.ImageStepId, "<p>Press the <strong>Quillwort</strong> button</p>");
        await RequestAsync(guide.Id, null, await app.Factory.UserIdAsync(GuideFixture.Eve));
        var review = (await StateAsync(Ed, guide.Id)).GetProperty("open");
        (await DecideAsync(Eve, guide.Id, review, "approve")).GetProperty("published").GetBoolean().Should().BeTrue();

        // Ed changes the step after it was published: readers search the version they read, its editors the guide as it is.
        await EditAsync(Ed, guide.Id, guide.ImageStepId, "<p>Press the <strong>Zebrafinch</strong> button</p>");
        (await SearchUntilAsync(Ed, "zebrafinch", found => found.Contains(guide.Id))).Should().Contain(guide.Id, "its editors search its draft");
        (await SearchUntilAsync(Vic, "quillwort", found => found.Contains(guide.Id))).Should().Contain(guide.Id, "readers search its published version");
        (await SearchAsync(Vic, "zebrafinch")).Should().NotContain(guide.Id, "a word only in the draft does not find it for its readers");
        (await SearchAsync(Nia, "zebrafinch")).Should().NotContain(guide.Id, "nor for an Editor of the workspace who only reads this guide");
        (await SearchAsync(Nia, "quillwort")).Should().Contain(guide.Id);
        (await SearchUntilAsync(Ed, "quillwort", found => !found.Contains(guide.Id))).Should().NotContain(guide.Id, "a word gone from the draft does not find it for its editors");
        (await SearchAsync(Eve, "zebrafinch")).Should().Contain(guide.Id, "Eve can edit it");
        (await SearchAsync(Ada, "zebrafinch")).Should().Contain(guide.Id, "admins edit every guide");
        (await SearchAsync(Vic, "ptarmigan quillwort")).Should().Contain(guide.Id, "a word in both versions finds it for everyone");
        (await SearchAsync(Ed, "ptarmigan zebrafinch")).Should().Contain(guide.Id);

        // Without Full-Text Search, simple matching follows the same rule (ADR 0014).
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var off = new FullTextSearch(Options.Create(new DatabaseOptions { FullTextSearch = false }), TimeProvider.System, NullLogger<FullTextSearch>.Instance);
            var library = ActivatorUtilities.CreateInstance<GuideLibrary>(scope.ServiceProvider, off);
            var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
            var vic = await app.Factory.UserIdAsync(GuideFixture.Vic);
            var ed = await app.Factory.UserIdAsync(GuideFixture.Ed);
            async Task<IEnumerable<Guid>> FindAsync(Guid userId, WorkspaceRole role, string q) =>
                (await library.ListAsync(acme, userId, role, new LibraryQuery(q), Token)).Items.Select(i => i.Id);
            (await FindAsync(vic, WorkspaceRole.Viewer, "quillwort")).Should().Contain(guide.Id);
            (await FindAsync(vic, WorkspaceRole.Viewer, "zebrafinch")).Should().NotContain(guide.Id);
            (await FindAsync(ed, WorkspaceRole.Editor, "zebrafinch")).Should().Contain(guide.Id);
            (await FindAsync(ed, WorkspaceRole.Editor, "quillwort")).Should().NotContain(guide.Id);
        }

        // A version published before its words were kept (an upgrade) gets them in the background; until then readers do
        // not find the guide by search, and never by its draft's words.
        await GuideData.ExecuteAsync(app.Factory, db => db.Database.ExecuteSqlAsync($"DELETE FROM [GuidePublishedSearchTexts] WHERE [GuideId] = {guide.Id}", Token));
        (await SearchUntilAsync(Vic, "quillwort", found => !found.Contains(guide.Id))).Should().NotContain(guide.Id);
        (await SearchAsync(Vic, "zebrafinch")).Should().NotContain(guide.Id);
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PublishedSearchTextScheduler>().RunAsync(Token);
        }

        await app.Factory.RunJobsAsync();
        (await SearchUntilAsync(Vic, "quillwort", found => found.Contains(guide.Id))).Should().Contain(guide.Id);
        (await GuideData.QueryAsync(app.Factory, db => db.Database.SqlQuery<int>($"SELECT [VersionNumber] AS [Value] FROM [GuidePublishedSearchTexts] WHERE [GuideId] = {guide.Id}").SingleAsync(Token)))
            .Should().Be(review.GetProperty("versionNumber").GetInt32());

        // Back to Draft, nothing is published: its readers no longer have it, and its words go with it.
        var rowVersion = (await GuideAsync(Ed, guide.Id)).GetProperty("rowVersion").GetString();
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion, status = "Draft" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await GuideData.QueryAsync(app.Factory, db => db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM [GuidePublishedSearchTexts] WHERE [GuideId] = {guide.Id}").SingleAsync(Token)))
            .Should().Be(0, "the trigger drops the words of a version that is published no more");
    }

    /// <summary>A guide of Ed's in a new folder requiring <paramref name="required"/> approvals, editable by Eve, readable by Vic.</summary>
    private async Task<(Guid Folder, SeededGuideWithOwner Guide)> HandbookGuideAsync(string title, int required)
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var olive = await app.Factory.UserIdAsync(GuideFixture.Olive);
        var folder = await app.Factory.CreateFolderAsync(acme, olive, $"Handbook {Guid.NewGuid():N}"[..20]);
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, title, folder.Id, uniqueImage: true);
        await app.Factory.ShareAsync(guide.Id, GuideFixture.Eve, SharePermission.Edit);
        (await app.Browser(GuideFixture.Olive).SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{folder.Id}/approvals", new { requiredApprovals = required }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();
        return (folder.Id, new SeededGuideWithOwner(guide.Id, guide.ImageStepId, guide.ImageKey, await app.Factory.UserIdAsync(GuideFixture.Ed)));
    }

    private async Task<JsonElement> RequestAsync(Guid guideId, string? message, params Guid[] reviewers)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/reviews", new { reviewerIds = reviewers, message });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static async Task<JsonElement> DecideAsync(TestBrowser browser, Guid guideId, JsonElement review, string action, string? comment = null)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/reviews/{review.GetProperty("id").GetGuid()}/{action}", new { comment });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static async Task<JsonElement> StateAsync(TestBrowser browser, Guid guideId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}/reviews/current", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static async Task RefusedAsync(Task<HttpResponseMessage> sending, string message)
    {
        var response = await sending;
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Token)).Should().Contain(message);
    }

    private static async Task<string> PageAsync(TestBrowser browser, string url)
    {
        var response = await browser.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync(Token);
    }

    private static async Task<JsonElement> GuideAsync(TestBrowser browser, Guid guideId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    /// <summary>The plain text of the first step as the person reads the guide.</summary>
    private static async Task<string> ReaderTextAsync(TestBrowser browser, Guid guideId)
    {
        var html = (await GuideAsync(browser, guideId)).GetProperty("steps")[0].GetProperty("instructionHtml").GetString()!;
        return System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", string.Empty);
    }

    private static async Task<string> ReaderTitleAsync(TestBrowser browser, Guid guideId) =>
        (await GuideAsync(browser, guideId)).GetProperty("title").GetString()!;

    private static async Task EditAsync(TestBrowser browser, Guid guideId, Guid stepId, string html)
    {
        var rowVersion = (await GuideAsync(browser, guideId)).GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == stepId).GetProperty("rowVersion").GetString();
        (await browser.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guideId}/steps/{stepId}", new { rowVersion, instructionHtml = html })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task RenameAsync(TestBrowser browser, Guid guideId, string title)
    {
        var rowVersion = (await GuideAsync(browser, guideId)).GetProperty("rowVersion").GetString();
        (await browser.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guideId}", new { rowVersion, title })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>The guides a search finds for the person, through the API.</summary>
    private static async Task<List<Guid>> SearchAsync(TestBrowser browser, string q)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides?q={Uri.EscapeDataString(q)}", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];
    }

    /// <summary>Searches until <paramref name="done"/> holds (Full-Text Search indexes in the background) or 45 seconds pass.</summary>
    private static async Task<List<Guid>> SearchUntilAsync(TestBrowser browser, string q, Func<List<Guid>, bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (true)
        {
            var found = await SearchAsync(browser, q);
            if (done(found) || DateTime.UtcNow > deadline)
            {
                return found;
            }

            await Task.Delay(250, Token);
        }
    }

    private static async Task<List<JsonElement>> LibraryAsync(TestBrowser browser, Guid folderId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides?folder={folderId}", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("items").EnumerateArray()];
    }

    private static async Task<List<Guid>> LibraryIdsAsync(TestBrowser browser, Guid folderId) =>
        [.. (await LibraryAsync(browser, folderId)).Select(i => i.GetProperty("id").GetGuid())];

    private async Task<byte[]> ReadAsync(string key)
    {
        await using var stream = await app.Factory.Services.GetRequiredService<Nabu.Core.Storage.IBlobStore>().OpenReadAsync(key, Token);
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy, Token);
        return copy.ToArray();
    }

    private sealed record SeededGuideWithOwner(Guid Id, Guid ImageStepId, string ImageKey, Guid OwnerId);
}
