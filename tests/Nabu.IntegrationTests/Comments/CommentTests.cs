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

namespace Nabu.IntegrationTests.Comments;

/// <summary>
/// COL-01 to COL-03 (ADR 0040): comments on a guide and its steps, in threads, resolved and reopened; edited by their
/// author and deleted by their author or someone who manages the guide; @mentions that notify only people who can see
/// the guide (C9). Ed's guide is in his personal space: Cora may comment on it, Vic may read it, Mia (a member) and
/// Gus (a guest) cannot see it.
/// </summary>
public sealed class CommentTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Ed = "ed@example.com";
    private const string Cora = "cora@example.com";
    private const string Vic = "vic@example.com";
    private const string Mia = "mia@example.com";
    private const string Gus = "gus@example.com";

    private NabuAppFactory _factory = null!;
    private TestBrowser _olive = null!;
    private TestBrowser _ed = null!;
    private TestBrowser _cora = null!;
    private TestBrowser _vic = null!;
    private SeededGuide _guide = null!;
    private Guid _acme;
    private Guid _coraId;
    private Guid _vicId;
    private Guid _miaId;
    private Guid _gusId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Url => $"/api/v1/guides/{_guide.Id}/comments";

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _olive = new TestBrowser(_factory);
        await _olive.SetupOwnerAsync(_factory);
        _acme = await _factory.WorkspaceIdAsync("Acme");
        var olive = await _factory.UserIdAsync("owner@example.com");
        await _factory.AddMemberAsync(_acme, Ed, WorkspaceRole.Editor);
        _coraId = await _factory.AddMemberAsync(_acme, Cora, WorkspaceRole.Viewer);
        _vicId = await _factory.AddMemberAsync(_acme, Vic, WorkspaceRole.Viewer);
        _miaId = await _factory.AddMemberAsync(_acme, Mia, WorkspaceRole.Viewer);
        _gusId = await _factory.AddMemberAsync(_acme, Gus, WorkspaceRole.Guest);
        _guide = await _factory.CreateGuideAsync(Ed, "Booking travel");
        await _factory.GrantAsync(_acme, ItemRef.Guide(_guide.Id), _coraId, AccessLevel.Comment, olive);
        await _factory.GrantAsync(_acme, ItemRef.Guide(_guide.Id), _vicId, AccessLevel.View, olive);
        _ed = await SignInAsync(Ed);
        _cora = await SignInAsync(Cora);
        _vic = await SignInAsync(Vic);
    }

    public async ValueTask DisposeAsync()
    {
        _olive.Dispose();
        _ed.Dispose();
        _cora.Dispose();
        _vic.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task People_who_can_comment_start_threads_reply_and_resolve()
    {
        var onGuide = await AddAsync(_ed, new { body = "Should we mention the **travel policy**?" });
        var onStep = await AddAsync(_cora, new { body = "This button moved last week.", stepId = _guide.ImageStepId });
        var reply = await AddAsync(_cora, new { body = "Yes, _please_.", threadId = Id(onGuide), stepId = _guide.TextStepId });
        reply.GetProperty("comment").GetProperty("stepId").ValueKind.Should().Be(JsonValueKind.Null, "a reply is on its thread's place, whatever it asks for");

        var list = await ListAsync(_vic);
        list.GetProperty("openCount").GetInt32().Should().Be(2);
        list.GetProperty("canComment").GetBoolean().Should().BeFalse("Vic may only read");
        var first = list.GetProperty("threads")[0];
        first.GetProperty("first").GetProperty("html").GetString().Should().Be("<p>Should we mention the <strong>travel policy</strong>?</p>");
        first.GetProperty("first").GetProperty("author").GetProperty("displayName").GetString().Should().Be("ed");
        first.GetProperty("first").GetProperty("source").ValueKind.Should().Be(JsonValueKind.Null, "only the author gets the text to edit");
        first.GetProperty("replies")[0].GetProperty("html").GetString().Should().Be("<p>Yes, <em>please</em>.</p>");
        (await ListAsync(_vic, $"?status=open&stepId={_guide.ImageStepId}")).GetProperty("threads").GetArrayLength().Should().Be(1);

        (await _cora.SendJsonAsync(HttpMethod.Post, $"{Url}/{Id(onStep)}/resolve")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(_vic)).GetProperty("threads").GetArrayLength().Should().Be(1, "resolved threads are not in the open list");
        var resolved = (await ListAsync(_vic, "?status=resolved")).GetProperty("threads")[0];
        resolved.GetProperty("resolvedBy").GetProperty("displayName").GetString().Should().Be("cora");

        // A reply reopens a resolved thread.
        await AddAsync(_ed, new { body = "It moved back.", threadId = Id(onStep) });
        (await ListAsync(_vic)).GetProperty("openCount").GetInt32().Should().Be(2);
        (await _factory.EventsAsync("comment.resolved")).Should().ContainSingle();
        (await _factory.EventsAsync("comment.reopened")).Should().ContainSingle();
        (await _factory.EventsAsync("comment.added")).Should().HaveCount(4);
    }

    [Fact]
    public async Task Readers_cannot_comment_and_others_cannot_see_the_comments()
    {
        var thread = await AddAsync(_ed, new { body = "Ready for review." });
        (await _vic.SendJsonAsync(HttpMethod.Post, Url, new { body = "Me too" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _vic.SendJsonAsync(HttpMethod.Post, $"{Url}/{Id(thread)}/resolve")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _vic.SendJsonAsync(HttpMethod.Get, $"{Url}/mention-candidates?q=ed", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var mia = await SignInAsync(Mia);
        (await mia.SendJsonAsync(HttpMethod.Get, Url, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a guide Mia cannot see has no comments for her");
        (await mia.SendJsonAsync(HttpMethod.Post, Url, new { body = "Hello" })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await _cora.SendJsonAsync(HttpMethod.Post, Url, new { body = "  " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _cora.SendJsonAsync(HttpMethod.Post, Url, new { body = new string('x', Comment.BodyMaxLength + 1) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _cora.SendJsonAsync(HttpMethod.Post, Url, new { body = "On a step of another guide", stepId = Guid.NewGuid() })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Only_the_author_edits_and_the_author_or_a_manager_deletes()
    {
        var cora = await AddAsync(_cora, new { body = "Typo in step 2" });
        var edited = await _cora.SendJsonAsync(HttpMethod.Patch, $"{Url}/{Id(cora)}", new { body = "Typo in step 2: *recieve*" });
        edited.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ListAsync(_vic)).GetProperty("threads")[0].GetProperty("first").GetProperty("editedUtc").ValueKind.Should().Be(JsonValueKind.String);
        (await _ed.SendJsonAsync(HttpMethod.Patch, $"{Url}/{Id(cora)}", new { body = "Changed by Ed" })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "even the guide's manager cannot put words in someone's mouth");

        var ed = await AddAsync(_ed, new { body = "Fixed.", threadId = Id(cora) });
        (await _cora.SendJsonAsync(HttpMethod.Delete, $"{Url}/{Id(ed)}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _vic.SendJsonAsync(HttpMethod.Delete, $"{Url}/{Id(cora)}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Ed manages his guide: he may delete Cora's comment. It starts a thread with a reply, so it stays as "deleted".
        (await _ed.SendJsonAsync(HttpMethod.Delete, $"{Url}/{Id(cora)}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var thread = (await ListAsync(_vic)).GetProperty("threads")[0];
        thread.GetProperty("first").GetProperty("deleted").GetBoolean().Should().BeTrue();
        thread.GetProperty("first").GetProperty("html").GetString().Should().BeEmpty();
        thread.GetProperty("replies").GetArrayLength().Should().Be(1);
        (await _factory.EventsAsync("comment.deleted")).Should().ContainSingle().Which.Should().Contain(_coraId.ToString());
        (await GuideData.QueryAsync(_factory, db => db.Comments.Where(c => c.Id == Id(cora)).Select(c => c.Body).SingleAsync(Ct))).Should().BeEmpty("the text is gone at once");

        // Without its reply the deleted thread disappears.
        (await _ed.SendJsonAsync(HttpMethod.Delete, $"{Url}/{Id(ed)}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(_vic, "?status=all")).GetProperty("threads").GetArrayLength().Should().Be(0);
        (await _ed.SendJsonAsync(HttpMethod.Delete, $"{Url}/{Id(ed)}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Mentions_notify_people_who_can_see_the_guide_and_warn_about_members_who_cannot()
    {
        var stranger = Guid.NewGuid();
        var body = $"{MarkdownLite.Mention(_vicId, "Vic")} and {MarkdownLite.Mention(_miaId, "Mia")}, also {MarkdownLite.Mention(_gusId, "Gus")} and {MarkdownLite.Mention(stranger, "Nobody")}";
        var saved = await AddAsync(_cora, new { body });

        saved.GetProperty("notNotified").EnumerateArray().Select(p => p.GetProperty("displayName").GetString()).Should().Equal(["mia"], "a mention gives no access: Mia is a member who cannot see the guide");
        var html = saved.GetProperty("comment").GetProperty("html").GetString();
        html.Should().Contain($"data-user-id=\"{_vicId}\">@vic</span>", "a mention shows the person's current name")
            .And.Contain($"data-user-id=\"{_miaId}\"")
            .And.Contain("also @Gus and @Nobody", "a guest who cannot see the guide, and someone who is not a member, are not mentions");
        html.Should().NotContain(_gusId.ToString()).And.NotContain(stranger.ToString());

        var added = JsonDocument.Parse((await _factory.EventsAsync("comment.added")).Single()).RootElement;
        added.GetProperty("mentionedUserIds").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(_vicId);
        (await GuideData.QueryAsync(_factory, db => db.CommentMentions.Select(m => m.UserId).ToListAsync(Ct))).Should().BeEquivalentTo([_vicId, _miaId]);

        // An edit notifies only people it mentions for the first time.
        var ed = await _factory.UserIdAsync(Ed);
        var edit = await _cora.SendJsonAsync(HttpMethod.Patch, $"{Url}/{Id(saved)}", new { body = body + " cc " + MarkdownLite.Mention(ed, "Ed") });
        edit.StatusCode.Should().Be(HttpStatusCode.OK);
        var edited = JsonDocument.Parse((await _factory.EventsAsync("comment.edited")).Single()).RootElement;
        edited.GetProperty("newlyMentionedUserIds").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(ed);

        // COL-06 (ADR 0041): the bell. Vic hears of the mention; Ed of the comment on his guide, then of the mention the
        // edit added (the most specific type each time); Mia, who cannot see the guide, hears of nothing.
        await _factory.RunJobsAsync();
        var told = await GuideData.QueryAsync(_factory, db => db.Notifications.Where(n => n.ItemId == _guide.Id).Select(n => new { n.UserId, n.Type, n.CommentId }).ToListAsync(Ct));
        told.Select(n => (n.UserId, n.Type)).Should().BeEquivalentTo([(_vicId, NotificationTypes.Mention), (ed, NotificationTypes.CommentOnYourItem), (ed, NotificationTypes.Mention)]);
        told.Should().OnlyContain(n => n.CommentId == Id(saved));
    }

    [Fact]
    public async Task The_mention_box_offers_only_people_who_can_see_and_guests_see_nobody()
    {
        var candidates = await (await _cora.SendJsonAsync(HttpMethod.Get, $"{Url}/mention-candidates?q=example.com", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        candidates.ValueKind.Should().Be(JsonValueKind.Array);
        (await (await _cora.SendJsonAsync(HttpMethod.Get, $"{Url}/mention-candidates?q=", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetArrayLength().Should().Be(0);

        // C9: the typeahead lists only people who can see the guide; Mia, who cannot, is not offered for a part of her name.
        var named = await (await _cora.SendJsonAsync(HttpMethod.Get, $"{Url}/mention-candidates?q=i", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var people = named.EnumerateArray().Select(c => (Name: c.GetProperty("displayName").GetString(), CanSee: c.GetProperty("canSee").GetBoolean())).ToList();
        people.Should().Equal([("Olive Owner", true), ("vic", true)], "the guest Gus never shows, nor does Cora herself, nor Mia who cannot see the guide");

        // Typing a member's whole address finds them, marked, so the author is warned that the mention gives no access.
        var mia = await (await _cora.SendJsonAsync(HttpMethod.Get, $"{Url}/mention-candidates?q={Mia}", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        mia.EnumerateArray().Select(c => (c.GetProperty("displayName").GetString(), c.GetProperty("canSee").GetBoolean())).Should().Equal([("mia", false)]);

        // USR-07: a Guest who may comment is offered nobody, so the mention box cannot list the workspace's people.
        var olive = await _factory.UserIdAsync("owner@example.com");
        await _factory.GrantAsync(_acme, ItemRef.Guide(_guide.Id), _gusId, AccessLevel.Comment, olive);
        using var gus = await SignInAsync(Gus);
        foreach (var q in new[] { "i", "example.com", Mia, Cora })
        {
            var offered = await gus.SendJsonAsync(HttpMethod.Get, $"{Url}/mention-candidates?q={Uri.EscapeDataString(q)}", antiforgery: false);
            offered.StatusCode.Should().Be(HttpStatusCode.OK);
            (await offered.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetArrayLength().Should().Be(0, $"a guest learns nothing about the workspace's people from '{q}'");
        }
    }

    [Fact]
    public async Task Comment_text_is_sanitised_and_comments_and_notifications_go_with_their_guide()
    {
        var saved = await AddAsync(_cora, new { body = "<script>alert(1)</script> [x](javascript:alert(1))" });
        saved.GetProperty("comment").GetProperty("html").GetString().Should().Be("<p>&lt;script&gt;alert(1)&lt;/script&gt; [x](javascript:alert(1))</p>");

        await _factory.RunJobsAsync();
        (await GuideData.QueryAsync(_factory, db => db.Notifications.CountAsync(n => n.ItemId == _guide.Id, Ct))).Should().BePositive("Ed hears of the comment on his guide");

        var ed = await _factory.UserIdAsync(Ed);
        var entry = await _factory.TrashGuideAsync(_guide.Id, ed);
        (await _factory.WithTrashAsync(t => t.DeleteForeverAsync(ed, entry, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        (await GuideData.QueryAsync(_factory, db => db.Comments.CountAsync(Ct))).Should().Be(0);
        (await GuideData.QueryAsync(_factory, db => db.CommentMentions.CountAsync(Ct))).Should().Be(0);
        (await GuideData.QueryAsync(_factory, db => db.Notifications.CountAsync(n => n.ItemId == _guide.Id, Ct))).Should().Be(0, "COL-06: notifications go with the guide");
    }

    private async Task<TestBrowser> SignInAsync(string email)
    {
        var browser = new TestBrowser(_factory);
        TestBrowser.IsRedirect((await browser.SignInAsync(email)).StatusCode).Should().BeTrue();
        await browser.OpenAsync("/");
        return browser;
    }

    private async Task<JsonElement> AddAsync(TestBrowser browser, object body)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Post, Url, body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task<JsonElement> ListAsync(TestBrowser browser, string query = "")
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, Url + query, antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static Guid Id(JsonElement saved) => saved.GetProperty("comment").GetProperty("id").GetGuid();
}
