using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Notifications;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// COL-04 for pages (ADR 0074, as ADR 0058 for guides): in a folder that requires approvals, someone who edits a page
/// sends it to reviewers who can edit it; the approval it needs publishes that version for its readers, whatever
/// happened to the page since; a request for changes closes the review; it can be withdrawn; the reviewers and the
/// person who asked are told (COL-06).
/// </summary>
public sealed class PageReviewTests(PageVersionFixture app) : IClassFixture<PageVersionFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(PageVersionFixture.Ed);

    private TestBrowser Eve => app.Browser(PageVersionFixture.Eve);

    private TestBrowser Olive => app.Browser(PageVersionFixture.Olive);

    private TestBrowser Vic => app.Browser(PageVersionFixture.Vic);

    [Fact]
    public async Task A_review_publishes_the_version_it_approved_and_readers_keep_it_while_the_page_changes_COL_04()
    {
        var folder = await app.Factory.CreateFolderAsync(app.WorkspaceId, app.OliveId, "Reviewed");
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{folder.Id}/approvals", new { requiredApprovals = 1 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var id = (await Ed.CreatePageAsync("Code of conduct", folder.Id)).Id();
        var url = $"/api/v1/pages/{id}/reviews";
        var eve = await app.Factory.UserIdAsync(PageVersionFixture.Eve);
        var ed = await app.Factory.UserIdAsync(PageVersionFixture.Ed);
        var vic = await app.Factory.UserIdAsync(PageVersionFixture.Vic);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{eve}", new { level = "Edit" })).StatusCode.Should().Be(HttpStatusCode.OK, "Eve edits the page with Ed");

        // Nothing to review yet; only people who can edit the page review it, never the person asking.
        (await Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { eve } }).RefusedAsync()).Should().Contain("Add a block before sending the page for review.");
        var text = await Ed.AddBlockAsync(id, "Text", new { html = "<p>Be kind.</p>" });
        (await Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = Array.Empty<Guid>() }).RefusedAsync()).Should().Contain("Choose a reviewer.");
        (await Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { ed } }).RefusedAsync()).Should().Contain("You cannot review your own request.");
        (await Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { vic } }).RefusedAsync()).Should().Contain("cannot edit this page, so cannot review it.");
        var candidates = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Get, $"{url}/candidates", null, antiforgery: false));
        candidates.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().Contain([eve, app.OliveId]).And.NotContain([ed, vic]);
        (await Vic.SendJsonAsync(HttpMethod.Get, $"{url}/current", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Ed sends it to Eve: the page is in review, the version is kept, Eve is told.
        var sent = await Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { eve }, message = "Please check the tone." });
        sent.StatusCode.Should().Be(HttpStatusCode.Created, await sent.Content.ReadAsStringAsync(Ct));
        sent.Headers.Location!.OriginalString.Should().Be($"{url}/current");
        (await sent.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("status").GetString().Should().Be("InReview");
        (await Ed.GetPageAsync(id)).GetProperty("status").GetString().Should().Be("InReview");
        var state = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Get, $"{url}/current", null, antiforgery: false));
        (state.GetProperty("requiredApprovals").GetInt32(), state.GetProperty("publishedNumber").ValueKind).Should().Be((1, JsonValueKind.Null));
        var open = state.GetProperty("open");
        open.GetProperty("message").GetString().Should().Be("Please check the tone.");
        var reviewed = open.GetProperty("versionNumber").GetInt32();
        await app.Factory.RunJobsAsync();
        var told = await NotificationsAsync(Eve);
        told.Should().Contain(n => n.GetProperty("type").GetString() == NotificationTypes.ReviewRequested && n.GetProperty("url").GetString() == $"/pages/{id}/edit#review");
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound, "nothing was approved yet");

        // The page changes after it was sent; Eve's approval publishes the version she reviewed.
        await Ed.UpdatedBlockAsync(id, text, new { html = "<p>Be very kind.</p>" });
        (await Vic.SendJsonAsync(HttpMethod.Post, $"{url}/{open.GetProperty("id").GetGuid()}/approve", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{open.GetProperty("id").GetGuid()}/approve", new { }).RefusedAsync()).Should().Contain("You were not asked to review this version.");
        var approved = await JsonAsync(Eve.SendJsonAsync(HttpMethod.Post, $"{url}/{open.GetProperty("id").GetGuid()}/approve", new { comment = "Looks good." }));
        (approved.GetProperty("published").GetBoolean(), approved.GetProperty("status").GetString()).Should().Be((true, "Published"));
        var read = await Vic.GetPageAsync(id);
        (read.GetProperty("shownVersionNumber").GetInt32(), read.GetProperty("blocks")[0].GetProperty("html").GetString()).Should().Be((reviewed, "<p>Be kind.</p>"));
        (await Ed.GetPageAsync(id)).GetProperty("blocks")[0].GetProperty("html").GetString().Should().Be("<p>Be very kind.</p>");
        (await app.Factory.EventsAsync("page.published")).Should().Contain(e => e.Contains(id.ToString()));
        await app.Factory.RunJobsAsync();
        (await NotificationsAsync(Ed)).Should().Contain(n => n.GetProperty("type").GetString() == NotificationTypes.ReviewApproved && n.GetProperty("itemName").GetString() == "Code of conduct");

        // Sent again to two people: one asking for changes closes the review; readers keep the published version.
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var again = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { eve, app.OliveId } }), HttpStatusCode.Created);
        // COL-04: pages share the reviews' code, so asking for changes needs a comment there too; approving does not.
        (await Olive.SendJsonAsync(HttpMethod.Post, $"{url}/{again.GetProperty("reviewId").GetGuid()}/request-changes", new { comment = " " }).RefusedAsync())
            .Should().Contain("Say what should change before you ask for changes.").And.Contain("\"comment\"");
        var changes = await JsonAsync(Olive.SendJsonAsync(HttpMethod.Post, $"{url}/{again.GetProperty("reviewId").GetGuid()}/request-changes", new { comment = "Too strong." }));
        changes.GetProperty("status").GetString().Should().Be("Published", "the page keeps its published version");
        state = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Get, $"{url}/current", null, antiforgery: false));
        (state.GetProperty("open").ValueKind, state.GetProperty("lastClosed").GetProperty("state").GetString()).Should().Be((JsonValueKind.Null, "ChangesRequested"));
        (await Vic.GetPageAsync(id)).GetProperty("blocks")[0].GetProperty("html").GetString().Should().Be("<p>Be kind.</p>");
        await app.Factory.RunJobsAsync();
        (await NotificationsAsync(Ed)).Should().Contain(n => n.GetProperty("type").GetString() == NotificationTypes.ChangesRequested);

        // A review can be withdrawn by whoever edits the page.
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var withdrawn = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { eve } }), HttpStatusCode.Created);
        (await JsonAsync(Eve.SendJsonAsync(HttpMethod.Post, $"{url}/{withdrawn.GetProperty("reviewId").GetGuid()}/withdraw", null))).GetProperty("status").GetString().Should().Be("Published");
        (await Eve.SendJsonAsync(HttpMethod.Post, $"{url}/{withdrawn.GetProperty("reviewId").GetGuid()}/approve", new { })).StatusCode.Should().Be(HttpStatusCode.Conflict, "the review is closed");
        (await GuideData.QueryAsync(app.Factory, db => db.PageReviews.Where(r => r.ItemId == id).Select(r => r.State).ToListAsync(Ct)))
            .Should().BeEquivalentTo([Core.Guides.GuideReviewState.Approved, Core.Guides.GuideReviewState.ChangesRequested, Core.Guides.GuideReviewState.Withdrawn]);
        (await app.Factory.EventsAsync("page.review_withdrawn")).Should().Contain(e => e.Contains(id.ToString()));

        // The editor has the guides' review panel, about the page.
        var editor = await Ed.OpenAsync($"/pages/{id}/edit");
        editor.QuerySelector("#open-review").Should().NotBeNull();
        var panel = editor.QuerySelector("#review-panel")!;
        (panel.GetAttribute("data-url"), panel.GetAttribute("data-item-type")).Should().Be((url, "Page"));
        panel.QuerySelector("#reviewer-filter")!.GetAttribute("placeholder").Should().Be("Find people who can edit this page");
    }

    [Fact]
    public async Task A_page_whose_folder_requires_no_approvals_is_published_by_its_status_COL_04()
    {
        var id = (await Ed.CreatePageAsync("Opening hours", app.Handbook.Id)).Id();
        await Ed.AddBlockAsync(id, "Text", new { html = "<p>Nine to five.</p>" });
        var eve = await app.Factory.UserIdAsync(PageVersionFixture.Eve);
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/reviews", new { reviewerIds = new[] { eve } }).RefusedAsync())
            .Should().Contain("This page's folder does not require approvals: set its status to Published instead.");
        (await Ed.OpenAsync($"/pages/{id}/edit")).QuerySelector("#review-panel").Should().BeNull();
    }

    private static async Task<List<JsonElement>> NotificationsAsync(TestBrowser browser) =>
        [.. (await JsonAsync(browser.SendJsonAsync(HttpMethod.Get, "/api/v1/notifications", null, antiforgery: false))).GetProperty("items").EnumerateArray()];

    private static async Task<JsonElement> JsonAsync(Task<HttpResponseMessage> sending, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = await sending;
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
