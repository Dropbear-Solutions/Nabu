using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Comments;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Library;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// COL-01 to COL-03 and USR-07 for pages (ADR 0074, as ADR 0040 for guides): people who can comment on a page start
/// threads on it or on one of its blocks, reply, resolve and reopen; readers read; the author edits and the author or
/// someone who manages the page deletes; @mentions notify only people who can see the page (COL-06), the mention box
/// offers only them, and a Guest is offered nobody; the comments go with the page when it is deleted forever.
/// </summary>
public sealed class PageCommentTests(PageVersionFixture app) : IClassFixture<PageVersionFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(PageVersionFixture.Ed);

    private TestBrowser Eve => app.Browser(PageVersionFixture.Eve);

    private TestBrowser Olive => app.Browser(PageVersionFixture.Olive);

    private TestBrowser Vic => app.Browser(PageVersionFixture.Vic);

    [Fact]
    public async Task People_who_can_comment_on_a_page_start_threads_on_it_and_its_blocks_reply_and_resolve_COL_01_COL_03()
    {
        var id = (await Ed.CreatePageAsync("Leave policy", app.Handbook.Id)).Id();
        var block = (await Ed.AddBlockAsync(id, "Text", new { html = "<p>Ask a week ahead.</p>" })).Id();
        var url = $"/api/v1/pages/{id}/comments";
        var eve = await app.Factory.UserIdAsync(PageVersionFixture.Eve);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{eve}", new { level = "Comment" })).StatusCode.Should().Be(HttpStatusCode.OK, "Editors view the pages of others; Ed lets Eve comment");

        var onPage = await AddAsync(Eve, url, new { body = "Should we mention **half days**?" });
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        var onBlock = await AddAsync(Eve, url, new { body = "A week is short.", stepId = block });
        onBlock.GetProperty("comment").GetProperty("stepId").GetGuid().Should().Be(block, "a page's block takes the place of a guide's step");
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        var reply = await AddAsync(Ed, url, new { body = "Yes, _please_.", threadId = Id(onPage) });
        reply.GetProperty("comment").GetProperty("threadId").GetGuid().Should().Be(Id(onPage));

        // Vic reads the comments but may not add any: Viewers have View on pages in shared folders.
        var list = await ListAsync(Vic, url);
        (list.GetProperty("openCount").GetInt32(), list.GetProperty("canComment").GetBoolean()).Should().Be((2, false));
        var first = list.GetProperty("threads")[0];
        first.GetProperty("first").GetProperty("html").GetString().Should().Be("<p>Should we mention <strong>half days</strong>?</p>");
        first.GetProperty("replies")[0].GetProperty("html").GetString().Should().Be("<p>Yes, <em>please</em>.</p>");
        (await ListAsync(Vic, $"{url}?stepId={block}")).GetProperty("threads").GetArrayLength().Should().Be(1);
        (await Vic.SendJsonAsync(HttpMethod.Post, url, new { body = "Me too" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Vic.SendJsonAsync(HttpMethod.Post, $"{url}/{Id(onPage)}/resolve")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // A step of a guide, or a block of another page, is not a place on this page.
        var other = (await Ed.CreatePageAsync("Other page", app.Handbook.Id)).Id();
        var otherBlock = (await Ed.AddBlockAsync(other, "Text", new { html = "<p>Elsewhere.</p>" })).Id();
        (await Eve.SendJsonAsync(HttpMethod.Post, url, new { body = "Wrong place", stepId = otherBlock })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{other}/comments", new { body = "Wrong thread", threadId = Id(onPage) })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Resolving and reopening.
        (await Eve.SendJsonAsync(HttpMethod.Post, $"{url}/{Id(onBlock)}/resolve")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(Vic, url)).GetProperty("openCount").GetInt32().Should().Be(1);
        (await ListAsync(Vic, $"{url}?status=resolved")).GetProperty("threads")[0].GetProperty("resolvedBy").GetProperty("displayName").GetString().Should().Be("eve");
        (await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/{Id(onBlock)}/reopen")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(Vic, url)).GetProperty("openCount").GetInt32().Should().Be(2);

        var added = (await app.Factory.EventsAsync("comment.added")).Where(e => e.Contains(id.ToString(), StringComparison.Ordinal)).ToList();
        added.Should().HaveCount(3);
        JsonDocument.Parse(added[0]).RootElement.GetProperty("itemType").GetString().Should().Be("Page");
        (await app.Factory.EventsAsync("comment.resolved")).Should().Contain(e => e.Contains(id.ToString(), StringComparison.Ordinal));
        (await app.Factory.EventsAsync("comment.reopened")).Should().Contain(e => e.Contains(id.ToString(), StringComparison.Ordinal));

        // The viewer has the guides' comments panel, about the page; Vic's says he may only read.
        var viewer = await Vic.OpenAsync($"/pages/{id}");
        viewer.QuerySelector("#open-comments").Should().NotBeNull();
        var panel = viewer.QuerySelector("#comments-panel")!;
        (panel.GetAttribute("data-url"), panel.GetAttribute("data-item-type"), panel.GetAttribute("data-can-comment")).Should().Be((url, "Page", "false"));
        viewer.QuerySelector("#comments-read-only")!.TextContent.Trim().Should().Be("You can read the comments on this page, but not add any.");
        viewer.QuerySelectorAll("script[src]").Select(s => s.GetAttribute("src")!).Should().Contain(s => s.StartsWith("/js/pages/comments.", StringComparison.Ordinal));
        (await Eve.OpenAsync($"/pages/{id}")).QuerySelector("#comments-panel")!.GetAttribute("data-can-comment").Should().Be("true");
    }

    [Fact]
    public async Task A_grant_of_comment_lets_a_viewer_comment_and_only_the_author_edits_or_a_manager_deletes_COL_01()
    {
        var id = (await Ed.CreatePageAsync("Fire drill", app.Handbook.Id)).Id();
        var url = $"/api/v1/pages/{id}/comments";
        var vic = await app.Factory.UserIdAsync(PageVersionFixture.Vic);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{vic}", new { level = "Comment" })).StatusCode.Should().Be(HttpStatusCode.OK);

        var mine = await AddAsync(Vic, url, new { body = "Where do we meet?" });
        (await Vic.SendJsonAsync(HttpMethod.Patch, $"{url}/{Id(mine)}", new { body = "Where do we meet outside?" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/{Id(mine)}", new { body = "Changed by Ed" })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "nobody puts words in someone's mouth");

        app.Clock.Advance(TimeSpan.FromSeconds(1));
        var eds = await AddAsync(Ed, url, new { body = "By the gate.", threadId = Id(mine) });
        (await Vic.SendJsonAsync(HttpMethod.Delete, $"{url}/{Id(eds)}").RefusedAsync(HttpStatusCode.Forbidden))
            .Should().Contain("Only the person who wrote a comment, or someone who manages the page, can delete it.");
        (await Eve.SendJsonAsync(HttpMethod.Delete, $"{url}/{Id(mine)}")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "Eve only views Ed's page");

        // Ed owns the page, so manages it: he deletes Vic's comment, which stays as "deleted" while it has a reply.
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"{url}/{Id(mine)}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var thread = (await ListAsync(Vic, url)).GetProperty("threads")[0];
        (thread.GetProperty("first").GetProperty("deleted").GetBoolean(), thread.GetProperty("replies").GetArrayLength()).Should().Be((true, 1));
        (await app.Factory.EventsAsync("comment.deleted")).Should().ContainSingle(e => e.Contains(id.ToString(), StringComparison.Ordinal)).Which.Should().Contain("Fire drill");
        (await Vic.SendJsonAsync(HttpMethod.Delete, $"{url}/{Id(eds)}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Mentions_notify_people_who_can_see_the_page_and_the_box_offers_nobody_else_COL_02_USR_07()
    {
        var hidden = await app.Factory.CreateFolderAsync(app.WorkspaceId, app.OliveId, "Board minutes", restricted: true);
        var id = (await Olive.CreatePageAsync("Agenda", hidden.Id)).Id();
        var url = $"/api/v1/pages/{id}/comments";
        var ed = await app.Factory.UserIdAsync(PageVersionFixture.Ed);
        var vic = await app.Factory.UserIdAsync(PageVersionFixture.Vic);
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{ed}", new { level = "Comment" })).StatusCode.Should().Be(HttpStatusCode.OK);

        // The box offers only people who can see the page: Olive, not Vic or Eve, who cannot.
        var offered = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Get, $"{url}/mention-candidates?q=e", null, antiforgery: false));
        offered.EnumerateArray().Select(c => (c.GetProperty("displayName").GetString(), c.GetProperty("canSee").GetBoolean())).Should().Equal([("Olive Owner", true)]);
        var whole = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Get, $"{url}/mention-candidates?q={Uri.EscapeDataString(PageVersionFixture.Vic)}", null, antiforgery: false));
        whole.EnumerateArray().Select(c => (c.GetProperty("displayName").GetString(), c.GetProperty("canSee").GetBoolean())).Should().Equal([("vic", false)], "a whole address is found, marked");

        // A mention of Vic, who cannot see the page, notifies nobody and is named back to Ed; Olive hears of both.
        var saved = await AddAsync(Ed, url, new { body = $"{MarkdownLite.Mention(app.OliveId, "Olive")} and {MarkdownLite.Mention(vic, "Vic")}: is this final?" });
        saved.GetProperty("notNotified").EnumerateArray().Select(p => p.GetProperty("displayName").GetString()).Should().Equal(["vic"]);
        await app.Factory.RunJobsAsync();
        var told = await GuideData.QueryAsync(app.Factory, db => db.Notifications.Where(n => n.ItemId == id && n.CommentId != null).Select(n => new { n.UserId, n.Type, n.ItemType }).ToListAsync(Ct));
        told.Select(n => (n.UserId, n.Type, n.ItemType)).Should().BeEquivalentTo([(app.OliveId, NotificationTypes.Mention, ItemType.Page)], "the most specific type; Vic hears of nothing");
        var bell = await JsonAsync(Olive.SendJsonAsync(HttpMethod.Get, "/api/v1/notifications", null, antiforgery: false));
        bell.GetProperty("items").EnumerateArray().Should().Contain(n => n.GetProperty("url").GetString() == $"/pages/{id}#comment-{Id(saved)}" && n.GetProperty("itemName").GetString() == "Agenda");

        // A comment on someone's page tells its owner.
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        await AddAsync(Ed, url, new { body = "Also: lunch?" });
        await app.Factory.RunJobsAsync();
        (await GuideData.QueryAsync(app.Factory, db => db.Notifications.CountAsync(n => n.ItemId == id && n.UserId == app.OliveId && n.Type == NotificationTypes.CommentOnYourItem, Ct))).Should().Be(1);

        // USR-07: a Guest who may comment is offered nobody.
        using var gus = await Olive.AddMemberAsync(app.Factory, "gus@pagecomments.example", WorkspaceRole.Guest);
        var gusId = await app.Factory.UserIdAsync("gus@pagecomments.example");
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{gusId}", new { level = "Comment" })).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var q in new[] { "e", "olive", PageVersionFixture.Ed })
        {
            (await JsonAsync(gus.SendJsonAsync(HttpMethod.Get, $"{url}/mention-candidates?q={Uri.EscapeDataString(q)}", null, antiforgery: false))).GetArrayLength().Should().Be(0, q);
        }

        (await AddAsync(gus, url, new { body = "Thanks." })).GetProperty("comment").GetProperty("author").GetProperty("displayName").GetString().Should().Be("gus");
        (await Vic.SendJsonAsync(HttpMethod.Get, url, null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a page Vic cannot see has no comments for him");
    }

    [Fact]
    public async Task Deleting_a_page_forever_removes_its_comments_mentions_and_notifications()
    {
        var id = (await Ed.CreatePageAsync("Short-lived", app.Handbook.Id)).Id();
        var url = $"/api/v1/pages/{id}/comments";
        await AddAsync(Olive, url, new { body = $"{MarkdownLite.Mention(await app.Factory.UserIdAsync(PageVersionFixture.Vic), "Vic")} see this" });
        await app.Factory.RunJobsAsync();
        (await GuideData.QueryAsync(app.Factory, db => db.Notifications.CountAsync(n => n.ItemId == id, Ct))).Should().BePositive();

        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var entry = await GuideData.QueryAsync(app.Factory, db => db.TrashEntries.Where(e => e.ItemType == ItemType.Page && e.ItemId == id).Select(e => e.Id).SingleAsync(Ct));
        var ed = await app.Factory.UserIdAsync(PageVersionFixture.Ed);
        (await app.Factory.WithTrashAsync(t => t.DeleteForeverAsync(ed, entry, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        (await GuideData.QueryAsync(app.Factory, db => db.Comments.CountAsync(c => c.ItemType == ItemType.Page && c.ItemId == id, Ct))).Should().Be(0);
        (await GuideData.QueryAsync(app.Factory, db => db.CommentMentions.CountAsync(m => db.Comments.Any(c => c.Id == m.CommentId && c.ItemId == id), Ct))).Should().Be(0);
        (await GuideData.QueryAsync(app.Factory, db => db.Notifications.CountAsync(n => n.ItemId == id, Ct))).Should().Be(0);
    }

    private static async Task<JsonElement> AddAsync(TestBrowser browser, string url, object body) =>
        await JsonAsync(browser.SendJsonAsync(HttpMethod.Post, url, body), HttpStatusCode.Created);

    private static Task<JsonElement> ListAsync(TestBrowser browser, string url) =>
        JsonAsync(browser.SendJsonAsync(HttpMethod.Get, url, null, antiforgery: false));

    private static Guid Id(JsonElement saved) => saved.GetProperty("comment").GetProperty("id").GetGuid();

    private static async Task<JsonElement> JsonAsync(Task<HttpResponseMessage> sending, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = await sending;
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
