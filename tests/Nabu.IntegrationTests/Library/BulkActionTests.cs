using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Pages;
using static Nabu.IntegrationTests.Library.BulkActionFixture;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// LIB-09 (ADR 0032): Ed, an Editor, runs each bulk action over a mix of guides: his own (Manage), one shared with him to
/// read, one shared with him to edit, one in a Restricted folder he cannot see, his own guide in the trash, one in
/// another workspace and one that never existed. Every guide is checked when the job reaches it, with the same commands
/// as the single actions; the report gives each skipped guide's title only while he can see it, and why.
/// </summary>
public sealed class BulkActionTests(BulkActionFixture app) : IClassFixture<BulkActionFixture>
{
    private const string NotFound = "The guide was not found.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser EdBrowser => app.Browser(Ed);

    [Fact]
    public async Task Move_moves_the_guides_Ed_manages_and_reports_the_rest()
    {
        var mix = await MixAsync("Move");

        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "move", guideIds = mix.Ids, folderId = app.Finance.Id });

        result.Status.Should().Be("Completed");
        result.Action.Should().Be("Move");
        result.FolderId.Should().Be(app.Finance.Id);
        (result.Total, result.Processed, result.Done, result.Skipped).Should().Be((7, 7, 1, 6));
        result.SkippedGuides.Should().Equal(mix.Report(
            new SkippedGuideDto(mix.ViewOnly.Id, mix.Title("shared to read"), "You need Manage access to this guide to move it."),
            new SkippedGuideDto(mix.Editable.Id, mix.Title("shared to edit"), "You need Manage access to this guide to move it.")));
        (await app.Factory.GuideRowAsync(mix.Mine.Id)).FolderId.Should().Be(app.Finance.Id);
        (await app.Factory.GuideRowAsync(mix.Editable.Id)).FolderId.Should().NotBe(app.Finance.Id);
        (await app.Factory.GuideRowAsync(mix.Hidden.Id)).FolderId.Should().Be(app.Board.Id);
        (await EventsAboutAsync("guide.moved", mix)).Should().BeEquivalentTo(new[] { mix.Mine.Id });
        await AssertNothingLeaksAsync(result.Id, mix);
    }

    [Fact]
    public async Task Tag_tags_the_guides_Ed_may_edit()
    {
        var mix = await MixAsync("Tag");

        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "tag", guideIds = mix.Ids, tag = "  Quarterly   review " });

        (result.Status, result.Tag, result.Done, result.Skipped).Should().Be(("Completed", "Quarterly review", 2, 5));
        result.SkippedGuides.Should().Equal(mix.Report(
            new SkippedGuideDto(mix.ViewOnly.Id, mix.Title("shared to read"), "You need Edit access to this guide to change its tags.")));
        (await app.Factory.TagsOfAsync(mix.Mine.Id)).Should().Equal("Quarterly review");
        (await app.Factory.TagsOfAsync(mix.Editable.Id)).Should().Equal("Quarterly review");
        (await app.Factory.TagsOfAsync(mix.ViewOnly.Id)).Should().BeEmpty();
        (await app.Factory.TagsOfAsync(mix.Hidden.Id)).Should().BeEmpty();
        await AssertNothingLeaksAsync(result.Id, mix);
    }

    [Fact]
    public async Task Delete_moves_the_guides_Ed_manages_to_the_trash()
    {
        var mix = await MixAsync("Delete");

        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "delete", guideIds = mix.Ids });

        (result.Status, result.Done, result.Skipped).Should().Be(("Completed", 1, 6));
        result.SkippedGuides.Should().Equal(mix.Report(
            new SkippedGuideDto(mix.ViewOnly.Id, mix.Title("shared to read"), "Only the guide's owner or a workspace admin can delete it."),
            new SkippedGuideDto(mix.Editable.Id, mix.Title("shared to edit"), "Only the guide's owner or a workspace admin can delete it.")));
        (await app.Factory.GuideRowAsync(mix.Mine.Id)).DeletedUtc.Should().NotBeNull("it is in the trash, where Ed can restore it");
        (await app.Factory.GuideRowAsync(mix.Editable.Id)).DeletedUtc.Should().BeNull();
        (await app.Factory.GuideRowAsync(mix.Hidden.Id)).DeletedUtc.Should().BeNull();
        (await EventsAboutAsync("guide.deleted", mix)).Should().BeEquivalentTo(new[] { mix.Trashed.Id, mix.Mine.Id }, "the guide in the trash was deleted before");
        await AssertNothingLeaksAsync(result.Id, mix);
    }

    [Fact]
    public async Task Share_and_unshare_change_who_can_read_the_guides_Ed_manages()
    {
        var mix = await MixAsync("Share");

        var shared = await EdBrowser.RunBulkAsync(app.Factory, new { action = "share", guideIds = mix.Ids, userId = app.VicId, permission = "View" });

        (shared.Status, shared.UserId, shared.Permission, shared.Done, shared.Skipped).Should().Be(("Completed", app.VicId, "View", 1, 6));
        shared.SkippedGuides.Should().Equal(mix.Report(
            new SkippedGuideDto(mix.ViewOnly.Id, mix.Title("shared to read"), "Only the guide's owner and workspace admins can share it."),
            new SkippedGuideDto(mix.Editable.Id, mix.Title("shared to edit"), "Only the guide's owner and workspace admins can share it.")));
        (await GrantOfVicAsync(mix.Mine.Id)).Should().Be(AccessLevel.View);
        (await GrantOfVicAsync(mix.Editable.Id)).Should().BeNull();

        var unshared = await EdBrowser.RunBulkAsync(app.Factory, new { action = "unshare", guideIds = mix.Ids, userId = app.VicId });

        (unshared.Status, unshared.Done, unshared.Skipped).Should().Be(("Completed", 1, 6));
        (await GrantOfVicAsync(mix.Mine.Id)).Should().BeNull();
        (await EventsAboutAsync("share.created", mix)).Should().BeEquivalentTo(new[] { mix.Mine.Id });
        (await EventsAboutAsync("share.removed", mix)).Should().BeEquivalentTo(new[] { mix.Mine.Id });

        // A person's refusal for one guide (a Viewer cannot be given Edit) is that guide's reason.
        var edit = await EdBrowser.RunBulkAsync(app.Factory, new { action = "share", guideIds = new[] { mix.Mine.Id }, userId = app.VicId, permission = "Edit" });
        edit.SkippedGuides.Should().Equal(new SkippedGuideDto(mix.Mine.Id, mix.Title("Ed's own"), "vic is a Viewer in this workspace, so they can only read guides."));
    }

    [Fact]
    public async Task Access_is_given_and_taken_away_for_a_team_or_a_person_on_the_guides_pages_and_folders_Ed_manages_LIB_09()
    {
        const string NeedsManage = "You need Manage access to change who can open this.";
        var mix = await MixAsync("Access");
        var page = await app.Factory.CreatePageAsync(app.Acme, app.EdId, "Access: Ed's page", app.Finance.Id);
        var audits = await app.Factory.CreateFolderAsync(app.Acme, app.OliveId, "Access: audits");
        (await app.Browser(Olive).SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{audits.Id}/access/users/{app.EdId}", new { level = "Manage" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var team = await CreateTeamAsync("Access: auditors", app.VicId);

        // A team at Edit on every item: each is checked for Manage when the job reaches it (Ed edits Finance, but
        // manages only the folder he was given Manage on).
        var given = await EdBrowser.RunBulkAsync(app.Factory, new
        {
            action = "GiveAccess",
            guideIds = mix.Ids,
            pageIds = new[] { page },
            folderIds = new[] { audits.Id, app.Finance.Id, app.Board.Id },
            teamId = team,
            level = "Edit",
        });

        (given.Status, given.TeamId, given.UserId, given.Level, given.Total, given.Done, given.Skipped).Should().Be(("Completed", (Guid?)team, (Guid?)null, "Edit", 11, 3, 8));
        given.SkippedGuides.Should().Equal(
        [
            .. mix.Report(
                new SkippedGuideDto(mix.ViewOnly.Id, mix.Title("shared to read"), NeedsManage),
                new SkippedGuideDto(mix.Editable.Id, mix.Title("shared to edit"), NeedsManage)),
            new SkippedGuideDto(app.Finance.Id, "Finance", NeedsManage),
            new SkippedGuideDto(app.Board.Id, null, "The folder was not found."),
        ]);
        (await GrantAsync(ItemType.Guide, mix.Mine.Id, PrincipalType.Team, team)).Should().Be(AccessLevel.Edit);
        (await GrantAsync(ItemType.Page, page, PrincipalType.Team, team)).Should().Be(AccessLevel.Edit);
        (await GrantAsync(ItemType.Folder, audits.Id, PrincipalType.Team, team)).Should().Be(AccessLevel.Edit);
        (await GrantAsync(ItemType.Folder, app.Finance.Id, PrincipalType.Team, team)).Should().BeNull();
        (await GrantAsync(ItemType.Guide, mix.Editable.Id, PrincipalType.Team, team)).Should().BeNull();
        (await PrincipalEventsAsync("access.granted", team)).Should().BeEquivalentTo(new[] { mix.Mine.Id, page, audits.Id });
        await app.Factory.RunJobsAsync();
        var details = JsonDocument.Parse(await AuditDetailsAsync(given.Id)).RootElement;
        (details.GetProperty("teamId").GetString(), details.GetProperty("level").GetString()).Should().Be((team.ToString(), "Edit"));

        // A person, at a level their role allows (a Viewer: at most Comment).
        var person = await EdBrowser.RunBulkAsync(app.Factory, new { action = "GiveAccess", guideIds = new[] { mix.Mine.Id }, pageIds = new[] { page }, userId = app.VicId, level = "Comment" });
        (person.Done, person.Skipped).Should().Be((2, 0));
        (await GrantOfVicAsync(mix.Mine.Id)).Should().Be(AccessLevel.Comment);
        (await GrantAsync(ItemType.Page, page, PrincipalType.User, app.VicId)).Should().Be(AccessLevel.Comment);

        // Taking the team's access away leaves the person's.
        var removed = await EdBrowser.RunBulkAsync(app.Factory, new { action = "RemoveAccess", guideIds = mix.Ids, pageIds = new[] { page }, folderIds = new[] { audits.Id, app.Finance.Id }, teamId = team });

        (removed.Status, removed.Done, removed.Skipped).Should().Be(("Completed", 3, 7));
        (await GrantAsync(ItemType.Guide, mix.Mine.Id, PrincipalType.Team, team)).Should().BeNull();
        (await GrantAsync(ItemType.Page, page, PrincipalType.Team, team)).Should().BeNull();
        (await GrantAsync(ItemType.Folder, audits.Id, PrincipalType.Team, team)).Should().BeNull();
        (await PrincipalEventsAsync("access.removed", team)).Should().BeEquivalentTo(new[] { mix.Mine.Id, page, audits.Id });
        (await GrantOfVicAsync(mix.Mine.Id)).Should().Be(AccessLevel.Comment, "only the team's access was taken away");
        await AssertNothingLeaksAsync(given.Id, mix);
    }

    [Fact]
    public async Task Each_guide_is_checked_when_the_job_reaches_it_not_when_the_action_was_asked_for()
    {
        var late = await app.Factory.CreateGuideAsync(Eve, "Shared after the request");
        var revoked = await app.Factory.CreateGuideAsync(Eve, "Unshared after the request");
        await app.Factory.ShareAsync(revoked.Id, Ed, SharePermission.Edit);
        var queued = await EdBrowser.QueueBulkAsync(new { action = "tag", guideIds = new[] { late.Id, revoked.Id }, tag = "Checked late" });

        await app.Factory.ShareAsync(late.Id, Ed, SharePermission.Edit);
        await app.Factory.UnshareAsync(revoked.Id, Ed);
        await app.Factory.RunJobsAsync();

        var result = await EdBrowser.BulkStatusAsync(queued.Id);
        (result.Done, result.Skipped).Should().Be((1, 1));
        result.SkippedGuides.Should().Equal(new SkippedGuideDto(revoked.Id, null, NotFound));
        (await app.Factory.TagsOfAsync(late.Id)).Should().Equal("Checked late");
        (await app.Factory.TagsOfAsync(revoked.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_report_shows_a_title_only_while_Ed_can_still_see_the_guide()
    {
        var guide = await app.Factory.CreateGuideAsync(Eve, "Read now, hidden later");
        await app.Factory.ShareAsync(guide.Id, Ed, SharePermission.View);
        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "delete", guideIds = new[] { guide.Id } });
        result.SkippedGuides.Should().Equal(new SkippedGuideDto(guide.Id, "Read now, hidden later", "Only the guide's owner or a workspace admin can delete it."));

        await app.Factory.UnshareAsync(guide.Id, Ed);

        var later = await EdBrowser.BulkStatusAsync(result.Id);
        later.SkippedGuides.Should().Equal(new SkippedGuideDto(guide.Id, null, NotFound));
        (await (await EdBrowser.GetAsync(BulkActions.StatusPath(result.Id))).Content.ReadAsStringAsync(Ct)).Should().NotContain("Read now, hidden later");
    }

    [Fact]
    public async Task What_the_action_is_given_is_checked_when_it_is_asked_for()
    {
        var mine = await app.Factory.CreateTextGuideAsync(Ed, "Checked parameters");
        var cases = new (object Body, string Field, string Title)[]
        {
            (new { guideIds = new[] { mine } }, "action", "Choose what to do with the guides: move, tag, delete, share, unshare or export."),
            (new { action = "delete", guideIds = Array.Empty<Guid>() }, "guideIds", "Choose at least one guide."),
            (new { action = "delete" }, "guideIds", "Choose at least one guide."),
            (new { action = "delete", guideIds = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()).ToArray() }, "guideIds", "Choose at most 500 guides at a time."),
            (new { action = "move", guideIds = new[] { mine } }, "folderId", "Choose a folder."),
            (new { action = "move", guideIds = new[] { mine }, folderId = app.Board.Id }, "folderId", "The folder was not found."),
            (new { action = "move", guideIds = new[] { mine }, folderId = Guid.NewGuid() }, "folderId", "The folder was not found."),
            (new { action = "tag", guideIds = new[] { mine }, tag = new string('x', 51) }, "tag", "A tag has 1 to 50 characters."),
            (new { action = "share", guideIds = new[] { mine }, userId = app.VicId }, "permission", "Choose View or Edit."),
            (new { action = "share", guideIds = new[] { mine }, userId = Guid.NewGuid(), permission = "Edit" }, "userId", "That person is not a member of this workspace."),
            (new { action = "unshare", guideIds = new[] { mine } }, "userId", "Choose a person."),
            (new { action = "export", guideIds = new[] { mine } }, "format", "Choose PDF, Word, HTML, Markdown or Nabu guide file."),

            // LIB-09: giving and taking away access; folders take part in nothing else.
            (new { action = "tag", guideIds = new[] { mine }, folderIds = new[] { app.Finance.Id }, tag = "Folders" }, "folderIds", "Only access can be changed on many folders at once."),
            (new { action = "GiveAccess", guideIds = new[] { mine }, userId = app.VicId }, "level", "Choose View, Comment, Edit or Manage."),
            (new { action = "GiveAccess", guideIds = new[] { mine }, level = "View" }, "userId", "Choose a person or a team."),
            (new { action = "GiveAccess", guideIds = new[] { mine }, userId = app.VicId, teamId = Guid.NewGuid(), level = "View" }, "teamId", "Choose a person or a team, not both."),
            (new { action = "GiveAccess", guideIds = new[] { mine }, teamId = Guid.NewGuid(), level = "View" }, "teamId", "That team is not in this workspace."),
            (new { action = "GiveAccess", guideIds = new[] { mine }, userId = Guid.NewGuid(), level = "View" }, "userId", "That person is not a member of this workspace."),
            (new { action = "GiveAccess", guideIds = new[] { mine }, userId = app.OliveId, level = "View" }, "userId", "owner is a workspace owner and can already manage everything."),
            (new { action = "GiveAccess", guideIds = new[] { mine }, userId = app.VicId, level = "Edit" }, "level", "vic is a Viewer in this workspace, so the most they can be given is “Can comment”."),
            (new { action = "RemoveAccess", folderIds = new[] { app.Finance.Id } }, "userId", "Choose a person or a team."),
        };

        foreach (var (body, field, title) in cases)
        {
            var refused = await EdBrowser.StartBulkAsync(body);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, title);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
            problem.GetProperty("title").GetString().Should().Be(title);
            problem.GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue(field);
        }

        (await EdBrowser.StartBulkAsync(new { action = "explode", guideIds = new[] { mine } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await EdBrowser.StartBulkAsync(new { action = 9, guideIds = new[] { mine } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await EdBrowser.SendJsonAsync(HttpMethod.Post, BulkActions.Path, new { action = "delete", guideIds = new[] { mine } }, antiforgery: false))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "cookie-authenticated API calls need the antiforgery header");

        // A Viewer may tag with a tag that exists, but not make one.
        (await app.Browser(Vic).StartBulkAsync(new { action = "tag", guideIds = new[] { mine }, tag = "A brand new tag" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await GuideData.QueryAsync(app.Factory, db => db.BulkActions.CountAsync(a => a.RequestedByUserId == app.VicId, Ct))).Should().Be(0);
    }

    [Fact]
    public async Task A_person_has_one_bulk_action_waiting_or_running_at_a_time()
    {
        var mine = await app.Factory.CreateTextGuideAsync(Ed, "One at a time");
        var first = await EdBrowser.QueueBulkAsync(new { action = "tag", guideIds = new[] { mine }, tag = "First" });

        var second = await EdBrowser.StartBulkAsync(new { action = "tag", guideIds = new[] { mine }, tag = "Second" });

        second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await second.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString()
            .Should().Be("You already have a bulk action in progress. Wait for it to finish, then try again.");
        (await app.Browser(Eve).QueueBulkAsync(new { action = "delete", guideIds = new[] { Guid.NewGuid() } })).Status.Should().Be("Queued", "the limit is per person");

        await app.Factory.RunJobsAsync();
        (await EdBrowser.BulkStatusAsync(first.Id)).Status.Should().Be("Completed");
        (await EdBrowser.RunBulkAsync(app.Factory, new { action = "tag", guideIds = new[] { mine }, tag = "Second" })).Done.Should().Be(1);
    }

    [Fact]
    public async Task A_finished_bulk_action_is_audited_once_with_its_counts()
    {
        var mix = await MixAsync("Audit");

        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "move", guideIds = mix.Ids, folderId = app.Finance.Id });

        var events = (await app.Factory.EventsAsync("bulk.finished")).Select(e => JsonDocument.Parse(e).RootElement).Where(e => e.GetProperty("bulkActionId").GetGuid() == result.Id).ToList();
        events.Should().ContainSingle();
        var finished = events[0];
        (finished.GetProperty("action").GetString(), finished.GetProperty("status").GetString()).Should().Be(("Move", "Completed"));
        (finished.GetProperty("requested").GetString(), finished.GetProperty("done").GetString(), finished.GetProperty("skipped").GetString()).Should().Be(("7", "1", "6"));
        finished.GetProperty("actorUserId").GetGuid().Should().Be(app.EdId);
        finished.GetProperty("workspaceId").GetGuid().Should().Be(app.Acme);

        var audit = await AuditEntriesAsync(result.Id);
        audit.Should().ContainSingle().Which.Should().Be(("bulk.finished", "BulkAction", (Guid?)app.EdId));
        var details = JsonDocument.Parse(await AuditDetailsAsync(result.Id)).RootElement;
        details.GetProperty("folderId").GetString().Should().Be(app.Finance.Id.ToString());
        details.GetProperty("done").GetString().Should().Be("1");
    }

    [Fact]
    public async Task Progress_is_pushed_to_the_person_who_started_it_and_nobody_else()
    {
        var guides = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            guides.Add(await app.Factory.CreateTextGuideAsync(Ed, $"Progress {i}"));
        }

        await using var edHub = BulkActions.Hub(app.Factory, EdBrowser);
        await using var eveHub = BulkActions.Hub(app.Factory, app.Browser(Eve));
        var edUpdates = new ConcurrentQueue<BulkActionDto>();
        var eveUpdates = new ConcurrentQueue<BulkActionDto>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        edHub.On<BulkActionDto>("bulkActionUpdated", update =>
        {
            edUpdates.Enqueue(update);
            if (update.Status is "Completed" or "Failed")
            {
                finished.TrySetResult();
            }
        });
        eveHub.On<BulkActionDto>("bulkActionUpdated", eveUpdates.Enqueue);
        await edHub.StartAsync(Ct);
        await eveHub.StartAsync(Ct);

        var queued = await EdBrowser.QueueBulkAsync(new { action = "tag", guideIds = guides, tag = "Live" });
        await app.Factory.RunJobsAsync();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var updates = edUpdates.Where(u => u.Id == queued.Id).ToList();
        updates.Select(u => u.Status).Should().Equal("Running", "Running", "Running", "Running", "Completed");
        updates.Select(u => u.Processed).Should().Equal(0, 1, 2, 3, 3);
        updates[^1].Should().Match<BulkActionDto>(u => u.Done == 3 && u.Skipped == 0 && u.SkippedGuides == null && u.DownloadUrl == null);
        eveUpdates.Should().BeEmpty("progress goes only to the person who started the bulk action");
        app.Notifications.For(queued.Id).Select(s => s.Position).Should().Equal(0, 1, 2, 3, 3);
    }

    [Fact]
    public async Task The_progress_hub_refuses_people_who_are_not_signed_in()
    {
        using var anonymous = new TestBrowser(app.Factory);
        await using var hub = BulkActions.Hub(app.Factory, anonymous);

        var connect = () => hub.StartAsync(Ct);

        await connect.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task A_person_lists_their_own_recent_bulk_actions_only()
    {
        var mine = await app.Factory.CreateTextGuideAsync(Ed, "Listed");
        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "tag", guideIds = new[] { mine }, tag = "Listed" });

        var list = await (await EdBrowser.GetAsync(BulkActions.Path)).Content.ReadFromJsonAsync<List<BulkActionDto>>(Ct);
        list!.Select(a => a.Id).Should().Contain(result.Id);
        list.Should().OnlyContain(a => a.SkippedGuides == null);

        var others = await (await app.Browser(Eve).GetAsync(BulkActions.Path)).Content.ReadFromJsonAsync<List<BulkActionDto>>(Ct);
        others!.Select(a => a.Id).Should().NotContain(result.Id);
    }

    /// <summary>The seven kinds of guide each test runs its action over, titled after <paramref name="label"/>.</summary>
    private async Task<Mix> MixAsync(string label)
    {
        var mine = await app.Factory.CreateTextGuideAsync(Ed, $"{label}: Ed's own");
        var viewOnly = await app.Factory.CreateTextGuideAsync(Eve, $"{label}: shared to read");
        await app.Factory.ShareAsync(viewOnly, Ed, SharePermission.View);
        var editable = await app.Factory.CreateTextGuideAsync(Eve, $"{label}: shared to edit");
        await app.Factory.ShareAsync(editable, Ed, SharePermission.Edit);
        var hidden = await app.Factory.CreateGuideAsync(Olive, $"{label}: board minutes", app.Board.Id);
        var trashed = await app.Factory.CreateTextGuideAsync(Ed, $"{label}: in the trash");
        await app.Factory.TrashGuideAsync(trashed, app.EdId);
        var foreign = await app.Factory.CreateTextGuideAsync(Mallory, $"{label}: Globex plans");
        return new Mix(label, new(mine), new(viewOnly), new(editable), new(hidden.Id), new(trashed), new(foreign), Guid.CreateVersion7());
    }

    /// <summary>The guides an event of <paramref name="type"/> was raised for, among those of <paramref name="mix"/>.</summary>
    private async Task<List<Guid>> EventsAboutAsync(string type, Mix mix) =>
        [.. (await app.Factory.EventsAsync(type))
            .Select(e => JsonDocument.Parse(e).RootElement.GetProperty("guideId").GetGuid())
            .Where(id => mix.Ids.Contains(id))];

    /// <summary>Neither the report nor the list ever names a guide Ed cannot see.</summary>
    private async Task AssertNothingLeaksAsync(Guid bulkActionId, Mix mix)
    {
        var status = await (await EdBrowser.GetAsync(BulkActions.StatusPath(bulkActionId))).Content.ReadAsStringAsync(Ct);
        var list = await (await EdBrowser.GetAsync(BulkActions.Path)).Content.ReadAsStringAsync(Ct);
        foreach (var hidden in new[] { "board minutes", "in the trash", "Globex plans" })
        {
            status.Should().NotContain(hidden);
            list.Should().NotContain(hidden);
        }
    }

    /// <summary>The items an event of <paramref name="type"/> (access.granted, access.removed) was raised for, for one person or team.</summary>
    private async Task<List<Guid>> PrincipalEventsAsync(string type, Guid principalId) =>
        [.. (await app.Factory.EventsAsync(type))
            .Select(e => JsonDocument.Parse(e).RootElement)
            .Where(e => e.GetProperty("principalId").GetGuid() == principalId)
            .Select(e => e.GetProperty("itemId").GetGuid())];

    private Task<AccessLevel?> GrantAsync(ItemType type, Guid itemId, PrincipalType principalType, Guid principalId) =>
        GuideData.QueryAsync(app.Factory, db => db.Grants
            .Where(g => g.ItemType == type && g.ItemId == itemId && g.PrincipalType == principalType && g.PrincipalId == principalId)
            .Select(g => (AccessLevel?)g.Level)
            .SingleOrDefaultAsync(Ct));

    private async Task<Guid> CreateTeamAsync(string name, params Guid[] members)
    {
        var team = new Team { WorkspaceId = app.Acme, Name = name, CreatedUtc = DateTime.UtcNow, CreatedByUserId = app.OliveId };
        await GuideData.ExecuteAsync(app.Factory, db =>
        {
            db.Teams.Add(team);
            db.TeamMembers.AddRange(members.Select(id => new TeamMember { TeamId = team.Id, UserId = id, AddedUtc = DateTime.UtcNow }));
            return Task.CompletedTask;
        });
        return team.Id;
    }

    private Task<AccessLevel?> GrantOfVicAsync(Guid guideId) =>
        GuideData.QueryAsync(app.Factory, db => db.Grants
            .Where(g => g.ItemType == ItemType.Guide && g.ItemId == guideId && g.PrincipalType == PrincipalType.User && g.PrincipalId == app.VicId)
            .Select(g => (AccessLevel?)g.Level)
            .SingleOrDefaultAsync(Ct));

    private string AdminAudit => new SqlConnectionStringBuilder(app.Factory.ConnectionString)
    {
        InitialCatalog = new SqlConnectionStringBuilder(app.Factory.AppConnectionStrings.Audit).InitialCatalog,
    }.ConnectionString;

    private async Task<List<(string Action, string TargetType, Guid? Actor)>> AuditEntriesAsync(Guid targetId)
    {
        await app.Factory.RunJobsAsync();
        await using var connection = new SqlConnection(AdminAudit);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand("SELECT [Action], [TargetType], [ActorUserId] FROM [AuditEntries] WHERE [TargetId] = @id", connection);
        command.Parameters.AddWithValue("@id", targetId);
        var rows = new List<(string, string, Guid?)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)));
        }

        return rows;
    }

    private async Task<string> AuditDetailsAsync(Guid targetId)
    {
        await using var connection = new SqlConnection(AdminAudit);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand("SELECT [DetailsJson] FROM [AuditEntries] WHERE [TargetId] = @id", connection);
        command.Parameters.AddWithValue("@id", targetId);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed record Ref(Guid Id);

    /// <summary>The guides of one test; <see cref="NotFound"/> is how the report shows the four Ed cannot see.</summary>
    private sealed record Mix(string Label, Ref Mine, Ref ViewOnly, Ref Editable, Ref Hidden, Ref Trashed, Ref Foreign, Guid Missing)
    {
        public Guid[] Ids => [Mine.Id, ViewOnly.Id, Editable.Id, Hidden.Id, Trashed.Id, Foreign.Id, Missing];

        public string Title(string what) => $"{Label}: {what}";

        /// <summary>The report Ed should get: <paramref name="visible"/>, then the four guides he cannot see, as "not found".</summary>
        public List<SkippedGuideDto> Report(params SkippedGuideDto[] visible) =>
        [
            .. visible,
            new(Hidden.Id, null, BulkActionTests.NotFound),
            new(Trashed.Id, null, BulkActionTests.NotFound),
            new(Foreign.Id, null, BulkActionTests.NotFound),
            new(Missing, null, BulkActionTests.NotFound),
        ];
    }
}
