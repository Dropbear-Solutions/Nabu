using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Events;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Workspaces;

namespace Nabu.IntegrationTests.Notifications;

/// <summary>Class fixture: an application with captured email and the "Acme" workspace of Olive (owner@example.com).</summary>
public sealed class NotificationFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public TestBrowser Owner { get; private set; } = null!;

    public Guid AcmeId { get; private set; }

    public Guid OwnerId { get; private set; }

    public async ValueTask InitializeAsync()
    {
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory);
        AcmeId = await Factory.WorkspaceIdAsync("Acme");
        OwnerId = await Factory.UserIdAsync("owner@example.com");
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>
/// COL-06 (ADR 0041): events become notifications for the right people, once each; the bell's API lists, counts and
/// marks them read; the notifications page shows them and saves email choices. Nobody reaches another person's
/// notifications, or a workspace they left.
/// </summary>
public sealed class NotificationTests(NotificationFixture app) : IClassFixture<NotificationFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_comment_tells_the_people_it_mentions_the_people_in_its_thread_and_the_owner_once_each()
    {
        var ed = await MemberAsync("ed.thread@example.com", WorkspaceRole.Editor);
        var eve = await MemberAsync("eve.thread@example.com", WorkspaceRole.Editor);
        var vic = await MemberAsync("vic.thread@example.com", WorkspaceRole.Viewer);
        var guide = await app.Factory.CreateGuideAsync("ed.thread@example.com", "Thread guide");
        await app.Factory.ShareAsync(guide.Id, "eve.thread@example.com", SharePermission.Edit);
        await app.Factory.ShareAsync(guide.Id, "vic.thread@example.com", SharePermission.View);

        // Eve starts a thread: Ed hears of a comment on his guide.
        var thread = await app.Factory.CommentAsync(guide.Id, eve, "Is step 2 right?");
        await app.Factory.RunJobsAsync();
        (await app.Factory.NotificationsAboutAsync(guide.Id)).Select(n => (n.UserId, n.Type))
            .Should().BeEquivalentTo([(ed, NotificationTypes.CommentOnYourItem)]);

        // Vic replies and mentions Ed: Ed hears of the mention only, Eve of a reply, and Vic of nothing.
        var reply = await app.Factory.CommentAsync(guide.Id, vic, "I think so,", thread, ed);
        await app.Factory.RunJobsAsync();
        var told = (await app.Factory.NotificationsAboutAsync(guide.Id)).Where(n => n.CommentId == reply).ToList();
        told.Select(n => (n.UserId, n.Type)).Should().BeEquivalentTo([(ed, NotificationTypes.Mention), (eve, NotificationTypes.Reply)]);
        told.Should().OnlyContain(n => n.ActorUserId == vic && n.WorkspaceId == app.AcmeId && n.ItemType == ItemType.Guide && n.ReadUtc == null);
    }

    [Fact]
    public async Task Nobody_is_told_who_cannot_open_the_guide_is_deactivated_or_is_an_API_key()
    {
        var ed = await MemberAsync("ed.filter@example.com", WorkspaceRole.Editor);
        var nia = await MemberAsync("nia.filter@example.com", WorkspaceRole.Editor);
        var dee = await MemberAsync("dee.filter@example.com", WorkspaceRole.Editor);
        var key = await app.Factory.ApiKeyAccountAsync(app.AcmeId, app.OwnerId, "Filter importer");
        var guide = await app.Factory.CreateGuideAsync("ed.filter@example.com", "Filter guide");
        await app.Factory.ShareAsync(guide.Id, "dee.filter@example.com", SharePermission.Edit);
        await app.Factory.GrantAsync(app.AcmeId, ItemRef.Guide(guide.Id), key, AccessLevel.View, ed);
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<MemberDeactivationService>().DeactivateAsync(app.AcmeId, app.OwnerId, dee, app.OwnerId, Ct)).Succeeded.Should().BeTrue();
        }

        // Ed mentions Nia (who cannot open his guide), Dee (deactivated), the key and Olive (an owner sees everything).
        await app.Factory.CommentAsync(guide.Id, ed, "Have a look", null, nia, dee, key, app.OwnerId);
        await app.Factory.RunJobsAsync();

        (await app.Factory.NotificationsAboutAsync(guide.Id)).Select(n => (n.UserId, n.Type))
            .Should().BeEquivalentTo([(app.OwnerId, NotificationTypes.Mention)], "Ed wrote it, and the others may not be told");
    }

    [Fact]
    public async Task Editing_a_comment_tells_only_the_people_it_newly_mentions()
    {
        var ed = await MemberAsync("ed.edit@example.com", WorkspaceRole.Editor);
        var eve = await MemberAsync("eve.edit@example.com", WorkspaceRole.Editor);
        var vic = await MemberAsync("vic.edit@example.com", WorkspaceRole.Viewer);
        var guide = await app.Factory.CreateGuideAsync("ed.edit@example.com", "Edit guide");
        await app.Factory.ShareAsync(guide.Id, "eve.edit@example.com", SharePermission.Edit);
        await app.Factory.ShareAsync(guide.Id, "vic.edit@example.com", SharePermission.View);

        var comment = await app.Factory.CommentAsync(guide.Id, ed, "Thoughts?", null, eve);
        await app.Factory.RunJobsAsync();
        await app.Factory.EditCommentAsync(comment, vic);
        await app.Factory.RunJobsAsync();

        (await app.Factory.NotificationsAboutAsync(guide.Id)).Select(n => (n.UserId, n.Type))
            .Should().BeEquivalentTo([(eve, NotificationTypes.Mention), (vic, NotificationTypes.Mention)]);
    }

    [Fact]
    public async Task New_access_tells_the_person_but_a_new_level_or_access_for_a_team_tells_nobody()
    {
        var (ed, edBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ed.access@example.com", WorkspaceRole.Editor);
        var (nia, niaBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "nia.access@example.com", WorkspaceRole.Editor);
        var tess = await MemberAsync("tess.access@example.com", WorkspaceRole.Editor);
        var guide = await app.Factory.CreateGuideAsync("ed.access@example.com", "Access guide");
        var team = new Team { WorkspaceId = app.AcmeId, Name = "Access team", CreatedUtc = DateTime.UtcNow, CreatedByUserId = app.OwnerId };
        await GuideData.ExecuteAsync(app.Factory, db =>
        {
            db.Teams.Add(team);
            db.TeamMembers.Add(new TeamMember { TeamId = team.Id, UserId = tess, AddedUtc = DateTime.UtcNow });
            return Task.CompletedTask;
        });

        (await edBrowser.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/access/users/{nia}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await edBrowser.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/access/users/{nia}", new { level = "Comment" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await edBrowser.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/access/teams/{team.Id}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await app.Factory.RunJobsAsync();

        var told = await app.Factory.NotificationsAboutAsync(guide.Id);
        told.Select(n => (n.UserId, n.Type, n.ActorUserId)).Should().BeEquivalentTo([(nia, NotificationTypes.AccessGranted, (Guid?)ed)]);
        (await app.Factory.NotificationsOfAsync(tess)).Should().BeEmpty("a team's members are not told");

        // A folder: Nia finds it at its address in the library.
        var folder = await app.Factory.CreateFolderAsync(app.AcmeId, app.OwnerId, "Shared with Nia");
        (await app.Owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{folder.Id}/access/users/{nia}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await app.Factory.RunJobsAsync();
        var list = await ListAsync(niaBrowser, "?pageSize=10");
        var item = list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("itemType").GetString() == "Folder");
        item.GetProperty("text").GetString().Should().Be("Olive Owner gave you access to “Shared with Nia”");
        item.GetProperty("url").GetString().Should().Be($"/w/acme?folder={folder.Id}");
        list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("itemType").GetString() == "Guide")
            .GetProperty("url").GetString().Should().Be($"/guides/{guide.Id}");
    }

    [Fact]
    public async Task The_same_event_delivered_again_makes_no_second_notification_or_email()
    {
        var ed = await MemberAsync("ed.again@example.com", WorkspaceRole.Editor);
        var eve = await MemberAsync("eve.again@example.com", WorkspaceRole.Editor);
        var guide = await app.Factory.CreateGuideAsync("ed.again@example.com", "Again guide");
        await app.Factory.ShareAsync(guide.Id, "eve.again@example.com", SharePermission.Edit);
        var comment = await app.Factory.CommentAsync(guide.Id, ed, "Please look", null, eve);
        await app.Factory.RunJobsAsync();
        app.Factory.Outbox.AllTo("eve.again@example.com").Should().ContainSingle("a mention is emailed at once by default");

        // The outbox delivers it again, as after a failure part-way.
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Data.NabuDbContext>();
            var message = await db.OutboxMessages.SingleAsync(m => m.Type == "comment.added" && m.PayloadJson.Contains(comment.ToString()), Ct);
            message.DispatchedUtc = null;
            scope.ServiceProvider.GetRequiredService<IJobQueue>().Enqueue(new DispatchOutboxMessage(message.Id));
            await db.SaveChangesAsync(Ct);
        }

        (await app.Factory.RunJobsAsync()).Should().BeGreaterThan(0);

        (await app.Factory.NotificationsOfAsync(eve)).Should().ContainSingle();
        app.Factory.Outbox.AllTo("eve.again@example.com").Should().ContainSingle();
    }

    [Fact]
    public async Task The_bell_lists_counts_and_marks_notifications_read()
    {
        var (ana, anaBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ana.bell@example.com", WorkspaceRole.Editor);
        var (ben, benBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ben.bell@example.com", WorkspaceRole.Editor);
        var guide = await app.Factory.CreateGuideAsync("ana.bell@example.com", "Ana's guide");
        await app.Factory.ShareAsync(guide.Id, "ben.bell@example.com", SharePermission.Edit);
        var first = await app.Factory.CommentAsync(guide.Id, ben, "First *note*");
        await app.Factory.CommentAsync(guide.Id, ben, "Second note");
        var third = await app.Factory.CommentAsync(guide.Id, ben, "Third note");
        await app.Factory.RunJobsAsync();

        // The bell in the navbar shows the count, for screen readers too.
        var page = await anaBrowser.OpenAsync("/");
        page.QuerySelector("#notification-bell")!.GetAttribute("data-unread").Should().Be("3");
        page.QuerySelector("#notification-badge")!.TextContent.Trim().Should().Be("3");
        page.QuerySelector("#notification-count-text")!.TextContent.Should().Be("3 unread notifications");
        (await CountAsync(anaBrowser)).Should().Be(3);

        var newest = await ListAsync(anaBrowser, "?pageSize=2");
        newest.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        newest.GetProperty("unread").GetInt32().Should().Be(3);
        var items = newest.GetProperty("items").EnumerateArray().ToList();
        items.Should().HaveCount(2);
        items[0].GetProperty("commentId").GetGuid().Should().Be(third, "the newest come first");
        items[0].GetProperty("text").GetString().Should().Be("ben.bell commented on “Ana's guide”");
        items[0].GetProperty("actor").GetProperty("displayName").GetString().Should().Be("ben.bell");
        items[0].GetProperty("excerpt").GetString().Should().Be("Third note");
        items[0].GetProperty("url").GetString().Should().Be($"/guides/{guide.Id}#comment-{third}");
        items[0].GetProperty("readUtc").ValueKind.Should().Be(JsonValueKind.Null);
        var oldest = (await ListAsync(anaBrowser, "?pageSize=2&page=2")).GetProperty("items").EnumerateArray().Single();
        oldest.GetProperty("excerpt").GetString().Should().Be("First note");

        // Someone else's notification does not exist for them, and stays unread.
        var id = oldest.GetProperty("id").GetGuid();
        (await benBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/notifications/{id}/read")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListAsync(benBrowser, string.Empty)).GetProperty("items").EnumerateArray().Should().NotContain(i => i.GetProperty("id").GetGuid() == id);

        (await anaBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/notifications/{id}/read")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CountAsync(anaBrowser)).Should().Be(2);
        var unread = (await ListAsync(anaBrowser, "?unread=true")).GetProperty("items").EnumerateArray().ToList();
        unread.Select(i => i.GetProperty("commentId").GetGuid()).Should().NotContain(first).And.HaveCount(2);

        var all = await anaBrowser.SendJsonAsync(HttpMethod.Post, "/api/v1/notifications/read-all");
        all.StatusCode.Should().Be(HttpStatusCode.OK);
        (await all.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("unread").GetInt32().Should().Be(0);
        (await CountAsync(anaBrowser)).Should().Be(0);
        (await app.Factory.NotificationsOfAsync(ana)).Should().OnlyContain(n => n.ReadUtc != null);
    }

    [Fact]
    public async Task Every_route_with_a_notification_id_answers_404_to_anyone_but_its_person()
    {
        var ana = await MemberAsync("ana.idor@example.com", WorkspaceRole.Editor);
        var (_, mallory) = await app.Factory.SignedInMemberAsync(app.AcmeId, "mallory.idor@example.com", WorkspaceRole.Owner);
        var guide = await app.Factory.CreateGuideAsync("ana.idor@example.com", "Private notes");
        await app.Factory.CommentAsync(guide.Id, app.OwnerId, "From Olive");
        await app.Factory.RunJobsAsync();
        var notification = (await app.Factory.NotificationsOfAsync(ana)).Single();

        var routes = app.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.Parameters.Any(p => p.Name == "notificationId"))
            .ToList();
        routes.Should().NotBeEmpty();
        foreach (var route in routes)
        {
            var method = route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Single() ?? "GET";
            var path = "/" + route.RoutePattern.RawText!.Trim('/').Replace("{notificationId:guid}", notification.Id.ToString(), StringComparison.Ordinal);
            (await mallory.SendJsonAsync(HttpMethod.Parse(method), path)).StatusCode.Should().Be(HttpStatusCode.NotFound, $"{method} {path}, even for a workspace owner");
        }

        (await app.Factory.NotificationsOfAsync(ana)).Single().ReadUtc.Should().BeNull();
    }

    [Fact]
    public async Task Notifications_hide_items_their_person_can_no_longer_open_and_workspaces_they_left()
    {
        var (cara, caraBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "cara.left@example.com", WorkspaceRole.Editor);
        var dan = await MemberAsync("dan.left@example.com", WorkspaceRole.Editor);
        var gil = await app.Factory.CreateOwnerOfNewWorkspaceAsync("gil.left@globex.example", "Globex Left");
        var globex = await app.Factory.WorkspaceIdAsync("Globex Left");
        await app.Factory.JoinAsync(globex, cara, WorkspaceRole.Editor);
        var dansGuide = await app.Factory.CreateGuideAsync("dan.left@example.com", "Dan's secret");
        await app.Factory.ShareAsync(dansGuide.Id, "cara.left@example.com", SharePermission.View);
        var gilsGuide = await app.Factory.CreateGuideAsync("gil.left@globex.example", "Globex plans");
        await app.Factory.ShareAsync(gilsGuide.Id, "cara.left@example.com", SharePermission.View);
        await app.Factory.CommentAsync(dansGuide.Id, dan, "Psst", null, cara);
        await app.Factory.CommentAsync(gilsGuide.Id, gil, "Hello", null, cara);
        await app.Factory.RunJobsAsync();
        (await CountAsync(caraBrowser)).Should().Be(2);

        // Dan stops sharing his guide: the notification stays, without the guide's name, text or link.
        await app.Factory.UnshareAsync(dansGuide.Id, "cara.left@example.com");
        var item = (await ListAsync(caraBrowser, string.Empty)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("itemId").GetGuid() == dansGuide.Id);
        item.GetProperty("text").GetString().Should().Be("dan.left mentioned you in a comment on a guide you can no longer open");
        item.GetProperty("itemName").ValueKind.Should().Be(JsonValueKind.Null);
        item.GetProperty("excerpt").ValueKind.Should().Be(JsonValueKind.Null);
        item.GetProperty("url").ValueKind.Should().Be(JsonValueKind.Null);

        // Deactivated in Globex: its notifications are gone from her list and her count.
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<MemberDeactivationService>().DeactivateAsync(globex, gil, cara, gil, Ct)).Succeeded.Should().BeTrue();
        }

        (await CountAsync(caraBrowser)).Should().Be(1);
        var left = (await ListAsync(caraBrowser, string.Empty)).GetProperty("items").EnumerateArray().ToList();
        left.Should().ContainSingle().Which.GetProperty("itemId").GetGuid().Should().Be(dansGuide.Id);
        var notification = (await app.Factory.NotificationsOfAsync(cara)).Single(n => n.ItemId == gilsGuide.Id);
        (await caraBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/notifications/{notification.Id}/read")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Email_preferences_start_at_the_defaults_and_change_one_type_at_a_time()
    {
        var (fay, browser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "fay.prefs@example.com", WorkspaceRole.Viewer);

        var preferences = await PreferencesAsync(browser);
        preferences.Should().Equal(
            ("comment.mention", "Immediately"),
            ("comment.reply", "DailyDigest"),
            ("comment.on_your_item", "DailyDigest"),
            ("access.granted", "DailyDigest"),
            ("item.ownership_transferred", "Immediately"),
            ("review.requested", "Immediately"),
            ("review.approved", "Immediately"),
            ("review.changes_requested", "Immediately"));

        var saved = await browser.SendJsonAsync(HttpMethod.Put, "/api/v1/notifications/preferences", new
        {
            preferences = new[] { new { type = "comment.mention", email = "Never" }, new { type = "comment.reply", email = "Immediately" } },
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await PreferencesAsync(browser)).Take(2).Should().Equal(("comment.mention", "Never"), ("comment.reply", "Immediately"));

        // Choosing a type's default again leaves no choice of one's own behind.
        (await browser.SendJsonAsync(HttpMethod.Put, "/api/v1/notifications/preferences", new { preferences = new[] { new { type = "comment.reply", email = "DailyDigest" } } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await GuideData.QueryAsync(app.Factory, db => db.NotificationPreferences.Where(p => p.UserId == fay).Select(p => p.Type).ToListAsync(Ct)))
            .Should().Equal("comment.mention");

        var unknown = await browser.SendJsonAsync(HttpMethod.Put, "/api/v1/notifications/preferences", new { preferences = new[] { new { type = "guide.liked", email = "Never" } } });
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await browser.SendJsonAsync(HttpMethod.Put, "/api/v1/notifications/preferences", new { preferences = new[] { new { type = "comment.reply", email = "Weekly" } } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PreferencesAsync(browser)).First().Should().Be(("comment.mention", "Never"), "a refused change changes nothing");
    }

    [Fact]
    public async Task The_notifications_page_lists_notifications_marks_them_read_and_saves_email_choices()
    {
        var (gwen, browser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "gwen.page@example.com", WorkspaceRole.Editor);
        var guide = await app.Factory.CreateGuideAsync("gwen.page@example.com", "Gwen's guide");
        var comment = await app.Factory.CommentAsync(guide.Id, app.OwnerId, "Nice work");
        await app.Factory.RunJobsAsync();

        var menu = await browser.OpenAsync("/");
        menu.QuerySelectorAll(".dropdown-menu a[href='/Account/Notifications']").Should().NotBeEmpty("the user menu and the bell link to the page");

        var page = await browser.OpenAsync("/Account/Notifications");
        var item = page.QuerySelector("#notification-page-list .notification-item")!;
        item.ClassList.Should().Contain("is-unread");
        item.QuerySelector("a.notification-link")!.GetAttribute("href").Should().Be($"/guides/{guide.Id}#comment-{comment}");
        item.TextContent.Should().Contain("Olive Owner commented on “Gwen's guide”").And.Contain("Nice work");
        page.QuerySelectorAll("#notification-preferences fieldset").Should().HaveCount(NotificationTypes.All.Count);
        page.QuerySelector("#preference-0-Immediately")!.HasAttribute("checked").Should().BeTrue("mentions are emailed at once by default");

        var saved = await browser.SubmitAsync("#notification-preferences", new Dictionary<string, string?> { ["Choices[0].Email"] = "DailyDigest", ["Choices[2].Email"] = "Never" });
        saved.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await browser.OpenAsync(TestBrowser.Location(saved))).QuerySelector("#preference-0-DailyDigest")!.HasAttribute("checked").Should().BeTrue();
        browser.Messages().Should().Contain("Your email settings are saved.");
        (await GuideData.QueryAsync(app.Factory, db => db.NotificationPreferences.Where(p => p.UserId == gwen).OrderBy(p => p.Type).ToListAsync(Ct)))
            .Select(p => (p.Type, p.Email)).Should().Equal(("comment.mention", NotificationEmail.DailyDigest), ("comment.on_your_item", NotificationEmail.Never));

        var read = await browser.SubmitAsync("#notification-page-read-all");
        read.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await browser.OpenAsync(TestBrowser.Location(read))).QuerySelector("#notification-page-list .is-unread").Should().BeNull();
        (await app.Factory.NotificationsOfAsync(gwen)).Should().OnlyContain(n => n.ReadUtc != null);
        (await browser.OpenAsync("/Account/Notifications?unread=true")).QuerySelector("#notification-page-empty")!.TextContent.Should().Be("You have no unread notifications.");
    }

    [Fact]
    public async Task Any_token_reads_its_persons_notifications_and_a_token_for_one_workspace_sees_that_one_only()
    {
        var (hal, browser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "hal.token@example.com", WorkspaceRole.Editor);
        var ivo = await app.Factory.CreateOwnerOfNewWorkspaceAsync("ivo.token@globex.example", "Globex Token");
        var globex = await app.Factory.WorkspaceIdAsync("Globex Token");
        await app.Factory.JoinAsync(globex, hal, WorkspaceRole.Editor);
        var acmeGuide = await app.Factory.CreateGuideAsync("hal.token@example.com", "Hal's Acme guide");
        var globexGuide = await app.Factory.CreateGuideAsync("ivo.token@globex.example", "Ivo's guide");
        await app.Factory.ShareAsync(globexGuide.Id, "hal.token@example.com", SharePermission.View);
        await app.Factory.CommentAsync(acmeGuide.Id, app.OwnerId, "From Acme");
        await app.Factory.CommentAsync(globexGuide.Id, ivo, "From Globex", null, hal);
        await app.Factory.RunJobsAsync();

        var everywhere = await browser.CreateTokenAsync("Bell everywhere", ["guides:read"]);
        var acmeOnly = await browser.CreateTokenAsync("Bell for Acme", ["recordings:write"], workspaceId: app.AcmeId);
        using var all = app.Factory.BearerClient(everywhere);
        using var acme = app.Factory.BearerClient(acmeOnly);

        (await (await all.GetAsync(new Uri("/api/v1/notifications/unread-count", UriKind.Relative), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("unread").GetInt32().Should().Be(2);
        var limited = await (await acme.GetAsync(new Uri("/api/v1/notifications", UriKind.Relative), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        limited.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("itemId").GetGuid()).Should().Equal(acmeGuide.Id);
        (await acme.PostAsync(new Uri("/api/v1/notifications/read-all", UriKind.Relative), null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.NotificationsOfAsync(hal)).Select(n => (n.ItemId, n.ReadUtc is null))
            .Should().BeEquivalentTo([((Guid?)acmeGuide.Id, false), ((Guid?)globexGuide.Id, true)], "a token for Acme marks only Acme's read");
    }

    [Fact]
    public async Task A_workspace_that_requires_two_factor_sign_in_shows_its_notifications_once_it_is_set_up()
    {
        var (kim, browser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "kim.2fa@example.com", WorkspaceRole.Editor);
        var lee = await app.Factory.CreateOwnerOfNewWorkspaceAsync("lee.2fa@locked.example", "Locked Co");
        var locked = await app.Factory.WorkspaceIdAsync("Locked Co");
        await app.Factory.JoinAsync(locked, kim, WorkspaceRole.Editor);
        var lockedGuide = await app.Factory.CreateGuideAsync("lee.2fa@locked.example", "Locked plans");
        await app.Factory.ShareAsync(lockedGuide.Id, "kim.2fa@example.com", SharePermission.View);
        var kimsGuide = await app.Factory.CreateGuideAsync("kim.2fa@example.com", "Kim's guide");
        await app.Factory.CommentAsync(lockedGuide.Id, lee, "Secret plan", null, kim);
        await app.Factory.CommentAsync(kimsGuide.Id, app.OwnerId, "Hello");
        await app.Factory.RunJobsAsync();
        (await CountAsync(browser)).Should().Be(2);

        // SEC-03: Locked Co now requires two-factor sign-in, which Kim has not set up: its notifications wait.
        await GuideData.ExecuteAsync(app.Factory, db => db.Workspaces.Where(w => w.Id == locked).ExecuteUpdateAsync(set => set.SetProperty(w => w.RequireTwoFactor, true), Ct));
        (await CountAsync(browser)).Should().Be(1);
        (await ListAsync(browser, string.Empty)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("itemId").GetGuid()).Should().Equal(kimsGuide.Id);
        var waiting = (await app.Factory.NotificationsOfAsync(kim)).Single(n => n.ItemId == lockedGuide.Id);
        (await browser.SendJsonAsync(HttpMethod.Post, $"/api/v1/notifications/{waiting.Id}/read")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await GuideData.ExecuteAsync(app.Factory, db => db.Users.Where(u => u.Id == kim).ExecuteUpdateAsync(set => set.SetProperty(u => u.TwoFactorEnabled, true), Ct));
        (await CountAsync(browser)).Should().Be(2);
    }

    [Fact]
    public async Task Visitors_get_nothing_and_signed_in_people_connect_to_the_bells_hub()
    {
        using var visitor = new TestBrowser(app.Factory);
        (await visitor.GetAsync("/api/v1/notifications")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await visitor.Client.PostAsync(new Uri("/hubs/notifications/negotiate?negotiateVersion=1", UriKind.Relative), null, Ct)).StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await app.Owner.Client.PostAsync(new Uri("/hubs/notifications/negotiate?negotiateVersion=1", UriKind.Relative), null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Owner.OpenAsync("/")).QuerySelector("#notification-bell")!.GetAttribute("data-signalr-src").Should().StartWith("/lib/signalr/dist/browser/signalr.min.js?v=");
    }

    private Task<Guid> MemberAsync(string email, WorkspaceRole role) => app.Factory.AddMemberAsync(app.AcmeId, email, role);

    private static async Task<JsonElement> ListAsync(TestBrowser browser, string query)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, "/api/v1/notifications" + query, antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<int> CountAsync(TestBrowser browser)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, "/api/v1/notifications/unread-count", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("unread").GetInt32();
    }

    private static async Task<List<(string Type, string Email)>> PreferencesAsync(TestBrowser browser)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, "/api/v1/notifications/preferences", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().Select(p => (p.GetProperty("type").GetString()!, p.GetProperty("email").GetString()!))];
    }
}
