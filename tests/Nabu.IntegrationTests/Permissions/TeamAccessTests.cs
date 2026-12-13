using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Permissions;

/// <summary>
/// USR-05 teams, USR-06 access to folders and guides at four levels, and USR-07 guests (ADR 0025). In Acme, owned by
/// Olive: Company (open) &gt; Board (Restricted) &gt; Minutes (open). Ed owns "Expenses" in Company; Olive owns "Q3
/// minutes" in Minutes. Ada is an Admin, Ed and Eve Editors, Vi a Viewer and Gus a Guest; Mallory is in Globex.
/// </summary>
public sealed class TeamAccessTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Olive = "owner@example.com";
    private const string Ada = "ada@example.com";
    private const string Ed = "ed@example.com";
    private const string Eve = "eve@example.com";
    private const string Vi = "vi@example.com";
    private const string Gus = "gus@example.com";
    private const string Mallory = "mallory@globex.example";

    private NabuAppFactory _factory = null!;
    private Guid _acme;
    private Guid _olive;
    private Folder _company = null!;
    private Folder _board = null!;
    private Folder _minutes = null!;
    private SeededGuide _expenses = null!;
    private SeededGuide _q3 = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _olive = await _factory.CreateOwnerOfNewWorkspaceAsync(Olive, "Acme");
        _acme = await _factory.WorkspaceIdAsync("Acme");
        await _factory.AddMemberAsync(_acme, Ada, WorkspaceRole.Admin);
        await _factory.AddMemberAsync(_acme, Ed, WorkspaceRole.Editor);
        await _factory.AddMemberAsync(_acme, Eve, WorkspaceRole.Editor);
        await _factory.AddMemberAsync(_acme, Vi, WorkspaceRole.Viewer);
        await _factory.AddMemberAsync(_acme, Gus, WorkspaceRole.Guest);
        await _factory.CreateOwnerOfNewWorkspaceAsync(Mallory, "Globex");
        _company = await _factory.CreateFolderAsync(_acme, _olive, "Company");
        _board = await _factory.CreateFolderAsync(_acme, _olive, "Board", _company, restricted: true);
        _minutes = await _factory.CreateFolderAsync(_acme, _olive, "Minutes", _board);
        _expenses = await _factory.CreateGuideAsync(Ed, "Expenses", _company.Id);
        _q3 = await _factory.CreateGuideAsync(Olive, "Q3 minutes", _minutes.Id);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Admins_make_teams_and_choose_who_is_in_them()
    {
        using var olive = await SignInAsync(Olive);
        var page = await olive.OpenAsync("/Workspace/Teams");
        page.QuerySelector("#no-teams").Should().NotBeNull();
        page.QuerySelector("#admin-menu a.dropdown-item[href='/w/acme/teams']").Should().NotBeNull("admins find teams in the navigation bar's Administration menu");

        await olive.SubmitAsync("#team-create", new Dictionary<string, string?> { ["name"] = "  Leaders \t team " });
        await olive.OpenAsync("/Workspace/Teams");
        olive.Messages().Should().Contain("Team created.");
        await olive.SubmitAsync("#team-create", new Dictionary<string, string?> { ["name"] = "leaders TEAM" });
        await olive.OpenAsync("/Workspace/Teams");
        olive.Messages().Should().Contain("There is already a team called leaders TEAM.");

        var ed = await _factory.UserIdAsync(Ed);
        var gus = await _factory.UserIdAsync(Gus);
        await olive.SubmitAsync(olive.FormNear("form[action*='handler=AddMember']", "Leaders team"), new Dictionary<string, string?> { ["userId"] = ed.ToString() });
        await olive.OpenAsync("/Workspace/Teams");
        await olive.SubmitAsync(olive.FormNear("form[action*='handler=AddMember']", "Leaders team"), new Dictionary<string, string?> { ["userId"] = gus.ToString() });
        page = await olive.OpenAsync("/Workspace/Teams");
        page.QuerySelectorAll("[data-team-id] .list-group-item").Select(i => i.TextContent).Should().HaveCount(2)
            .And.Contain(t => t.Contains("ed@example.com", StringComparison.Ordinal))
            .And.Contain(t => t.Contains("gus@example.com", StringComparison.Ordinal) && t.Contains("Guest", StringComparison.Ordinal));
        page.QuerySelector("h2[id^='team-']")!.TextContent.Should().Contain("(2 members)");

        await olive.SubmitAsync($"form[action*='handler=RemoveMember'][action*='userId={gus}']");
        await olive.OpenAsync("/Workspace/Teams");
        await olive.SubmitAsync(olive.FormNear("form[action*='handler=Rename']", "Leaders team"), new Dictionary<string, string?> { ["name"] = "Leaders" });
        page = await olive.OpenAsync("/Workspace/Teams");
        page.QuerySelector("h2[id^='team-']")!.TextContent.Should().Contain("Leaders").And.Contain("(1 member)");
        var team = await TeamIdAsync("Leaders");
        (await _factory.QueryAsync(db => db.TeamMembers.Where(m => m.TeamId == team).Select(m => m.UserId).ToListAsync(Ct))).Should().Equal(ed);

        // A team's access goes with it; its members keep their own.
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_board.Id}/access/teams/{team}", new { level = "Edit" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await _factory.GrantAsync(_acme, ItemRef.Folder(_board.Id), ed, AccessLevel.View, _olive);
        await olive.OpenAsync("/Workspace/Teams");
        var delete = olive.FormNear("form[action*='handler=Delete']", "Leaders");
        delete.GetAttribute("data-confirm").Should().Contain("The access it was given is removed");
        await olive.SubmitAsync(delete);
        (await _factory.QueryAsync(db => db.Teams.AnyAsync(Ct))).Should().BeFalse();
        (await _factory.QueryAsync(db => db.Grants.Where(g => g.ItemId == _board.Id).Select(g => g.PrincipalId).ToListAsync(Ct))).Should().Equal(ed);

        (await _factory.EventsAsync("team.created")).Should().ContainSingle();
        (await _factory.EventsAsync("team.member_added")).Should().HaveCount(2);
        (await _factory.EventsAsync("team.member_removed")).Should().ContainSingle();
        (await _factory.EventsAsync("team.renamed")).Should().ContainSingle();
        (await _factory.EventsAsync("team.deleted")).Should().ContainSingle();

        // Only admins manage teams.
        using var editor = await SignInAsync(Ed);
        TestBrowser.Location(await editor.GetAsync("/w/acme/teams")).Should().StartWith("/Account/AccessDenied");
        (await editor.OpenAsync("/")).QuerySelector("a[href='/w/acme/teams']").Should().BeNull();
    }

    [Fact]
    public async Task A_team_given_access_to_a_restricted_folder_opens_it_for_its_members_within_their_roles()
    {
        var leaders = await CreateTeamAsync("Leaders", Ed, Vi);
        using var olive = await SignInAsync(Olive);
        using var ed = await SignInAsync(Ed);
        using var vi = await SignInAsync(Vi);
        (await FolderLevelsAsync(ed)).Should().ContainKey("Company").And.NotContainKey("Board");
        (await ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_q3.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ed.GetAsync($"/w/acme?folder={_board.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var given = await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_board.Id}/access/teams/{leaders}", new { level = "Edit" });
        given.StatusCode.Should().Be(HttpStatusCode.OK);
        var entry = await given.Content.ReadFromJsonAsync<JsonElement>(Ct);
        (entry.GetProperty("principalType").GetString(), entry.GetProperty("name").GetString(), entry.GetProperty("level").GetString(), entry.GetProperty("members").GetInt32())
            .Should().Be(("Team", "Leaders", "Edit", 2));

        // Edit reaches everything in Board; the Viewer in the team gets no more than Comment.
        var levels = await FolderLevelsAsync(ed);
        (levels["Board"], levels["Minutes"]).Should().Be(("Edit", "Edit"));
        (await ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_q3.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ed.GetAsync($"/w/acme?folder={_minutes.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await FolderLevelsAsync(vi))["Board"].Should().Be("Comment");

        // Edit is not Manage: Ed sees the folder but cannot change who has access.
        (await ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/folders/{_board.Id}/access")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_board.Id}/access/teams/{leaders}", new { level = "Manage" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ed.OpenAsync($"/?folder={_board.Id}")).QuerySelector("#share-folder").Should().BeNull();
        (await olive.OpenAsync($"/?folder={_board.Id}")).QuerySelector("#share-folder").Should().NotBeNull();

        var listed = await (await olive.SendJsonAsync(HttpMethod.Get, $"/api/v1/folders/{_board.Id}/access")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        listed.GetProperty("owner").ValueKind.Should().Be(JsonValueKind.Null, "folders have no owner");
        listed.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("name").GetString() + " " + e.GetProperty("level").GetString()).Should().Equal("Leaders Edit");

        (await olive.SendJsonAsync(HttpMethod.Delete, $"/api/v1/folders/{_board.Id}/access/teams/{leaders}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await olive.SendJsonAsync(HttpMethod.Delete, $"/api/v1/folders/{_board.Id}/access/teams/{leaders}")).StatusCode.Should().Be(HttpStatusCode.NoContent, "taking away access that is not there is not an error");
        (await FolderLevelsAsync(ed)).Should().NotContainKey("Board");
        (await ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_q3.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var granted = await _factory.EventsAsync("access.granted");
        granted.Should().ContainSingle().Which.Should().Contain("\"principalType\":\"Team\"").And.Contain("\"level\":\"Edit\"");
        (await _factory.EventsAsync("access.removed")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_teams_edit_on_a_folder_edits_guides_in_its_subfolders_until_the_member_leaves_the_team_criterion_2()
    {
        // v0.5 acceptance criterion 2. Eve is an Editor who cannot see Board (Restricted) or Minutes inside it.
        var leaders = await CreateTeamAsync("Board team", Eve);
        var eveId = await _factory.UserIdAsync(Eve);
        using var olive = await SignInAsync(Olive);
        using var eve = await SignInAsync(Eve);
        (await eve.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_q3.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_board.Id}/access/teams/{leaders}", new { level = "Edit" })).StatusCode.Should().Be(HttpStatusCode.OK);

        // Edit on Board reaches Q3 minutes, in Minutes below it: Eve changes it.
        var read = await (await eve.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_q3.Id}")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        read.GetProperty("permission").GetString().Should().Be("Edit");
        var patched = await eve.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{_q3.Id}", new { rowVersion = read.GetProperty("rowVersion").GetString(), title = "Q3 minutes, corrected" });
        patched.StatusCode.Should().Be(HttpStatusCode.OK, await patched.Content.ReadAsStringAsync(Ct));
        (await _factory.QueryAsync(db => db.Guides.Where(g => g.Id == _q3.Id).Select(g => g.Title).SingleAsync(Ct))).Should().Be("Q3 minutes, corrected");
        (await eve.GetAsync($"/guides/{_q3.Id}/edit")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Taken out of the team, her very next request is refused: no cache, no sign-in again needed.
        (await olive.SendJsonAsync(HttpMethod.Delete, $"/api/v1/workspace/teams/{leaders}/members/{eveId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await eve.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_q3.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        read = await (await olive.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_q3.Id}")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        (await eve.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{_q3.Id}", new { rowVersion = read.GetProperty("rowVersion").GetString(), title = "Too late" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await eve.GetAsync($"/guides/{_q3.Id}/edit")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await FolderLevelsAsync(eve)).Should().NotContainKey("Board").And.NotContainKey("Minutes");
        (await _factory.EventsAsync("team.member_removed")).Should().ContainSingle();
    }

    [Fact]
    public async Task Levels_are_capped_by_role_and_owners_and_admins_are_not_offered()
    {
        using var olive = await SignInAsync(Olive);
        var url = $"/api/v1/guides/{_expenses.Id}/access";
        var vi = await _factory.UserIdAsync(Vi);
        var gus = await _factory.UserIdAsync(Gus);

        await ExpectRefusedAsync(olive, $"{url}/users/{vi}", "Edit", "vi is a Viewer in this workspace, so the most they can be given is “Can comment”.");
        await ExpectRefusedAsync(olive, $"{url}/users/{gus}", "Manage", "gus is a Guest in this workspace, so the most they can be given is “Can comment”.");
        await ExpectRefusedAsync(olive, $"{url}/users/{await _factory.UserIdAsync(Ada)}", "View", "ada is a workspace admin and can already manage everything.");
        await ExpectRefusedAsync(olive, $"{url}/users/{await _factory.UserIdAsync(Ed)}", "View", "ed owns this guide.");
        await ExpectRefusedAsync(olive, $"{url}/users/{await _factory.UserIdAsync(Mallory)}", "View", "That person is not a member of this workspace.");
        await ExpectRefusedAsync(olive, $"{url}/teams/{Guid.NewGuid()}", "View", "That team is not in this workspace.");
        await ExpectRefusedAsync(olive, $"{url}/users/{vi}", "None", "Choose View, Comment, Edit or Manage.");
        (await olive.SendJsonAsync(HttpMethod.Put, $"{url}/users/{vi}", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _factory.QueryAsync(db => db.Grants.AnyAsync(g => g.ItemId == _expenses.Id, Ct))).Should().BeFalse();

        (await olive.SendJsonAsync(HttpMethod.Put, $"{url}/users/{vi}", new { level = "Comment" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await olive.SendJsonAsync(HttpMethod.Put, $"{url}/users/{gus}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await olive.SendJsonAsync(HttpMethod.Put, $"{url}/users/{vi}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await olive.SendJsonAsync(HttpMethod.Put, $"{url}/users/{vi}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var granted = await _factory.EventsAsync("access.granted");
        granted.Should().HaveCount(3, "giving the level someone already has changes nothing");
        granted.Should().ContainSingle(e => e.Contains("\"previousLevel\":\"Comment\"", StringComparison.Ordinal));

        var list = await (await olive.SendJsonAsync(HttpMethod.Get, url)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        list.GetProperty("owner").GetProperty("displayName").GetString().Should().Be("ed");
        list.GetProperty("entries").EnumerateArray().Select(e => $"{e.GetProperty("name").GetString()} {e.GetProperty("level").GetString()} {e.GetProperty("maxLevel").GetString()} {e.GetProperty("role").GetString()}")
            .Should().Equal("gus View Comment Guest", "vi View Comment Viewer");

        // Candidates: teams first, then people not already given access, never owners, admins, the guide's owner or oneself.
        await CreateTeamAsync("Finance", Eve);
        var candidates = await (await olive.SendJsonAsync(HttpMethod.Get, $"{url}/candidates?q=")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        candidates.EnumerateArray().Select(c => $"{c.GetProperty("principalType").GetString()} {c.GetProperty("name").GetString()} {c.GetProperty("maxLevel").GetString()}")
            .Should().Equal("Team Finance Manage", "User eve Manage");
        var search = await (await olive.SendJsonAsync(HttpMethod.Get, $"{url}/candidates?q=EVE%40")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        search.EnumerateArray().Select(c => c.GetProperty("name").GetString()).Should().Equal("eve");

        // The SHR-01 routes still work for people, with View or Edit.
        var shares = await (await olive.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_expenses.Id}/shares")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        shares.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("displayName").GetString() + " " + p.GetProperty("permission").GetString()).Should().Contain("vi View");
    }

    [Fact]
    public async Task Access_from_folders_above_is_listed_down_to_the_nearest_restricted_folder()
    {
        var leaders = await CreateTeamAsync("Leaders", Ed);
        using var olive = await SignInAsync(Olive);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_company.Id}/access/teams/{leaders}", new { level = "Edit" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_board.Id}/access/users/{await _factory.UserIdAsync(Eve)}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await InheritedAsync(olive, $"/api/v1/guides/{_expenses.Id}/access")).Should().Equal("Leaders Edit from Company");
        (await InheritedAsync(olive, $"/api/v1/guides/{_q3.Id}/access")).Should().Equal(["eve View from Board"], "Board is Restricted: Company's access stops there");
        (await InheritedAsync(olive, $"/api/v1/folders/{_minutes.Id}/access")).Should().Equal("eve View from Board");
        (await InheritedAsync(olive, $"/api/v1/folders/{_board.Id}/access")).Should().BeEmpty();
        (await InheritedAsync(olive, $"/api/v1/folders/{_company.Id}/access")).Should().BeEmpty();

        // Someone who manages the guide but cannot see the folder above it is not told its name.
        await _factory.GrantAsync(_acme, ItemRef.Guide(_q3.Id), await _factory.UserIdAsync(Ed), AccessLevel.Manage, _olive);
        using var ed = await SignInAsync(Ed);
        (await InheritedAsync(ed, $"/api/v1/guides/{_q3.Id}/access")).Should().Equal("eve View from ?");
    }

    [Fact]
    public async Task People_who_manage_a_folder_share_it_without_being_admins()
    {
        using var olive = await SignInAsync(Olive);
        var eveId = await _factory.UserIdAsync(Eve);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_company.Id}/access/users/{eveId}", new { level = "Manage" })).StatusCode.Should().Be(HttpStatusCode.OK);

        using var eve = await SignInAsync(Eve);
        var vi = await _factory.UserIdAsync(Vi);
        (await eve.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_company.Id}/access/users/{vi}", new { level = "Comment" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var candidates = await (await eve.SendJsonAsync(HttpMethod.Get, $"/api/v1/folders/{_company.Id}/access/candidates")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        candidates.EnumerateArray().Select(c => c.GetProperty("name").GetString()).Should().Equal("ed", "gus");

        // Manage on Company does not reach into the Restricted Board, which Eve cannot even see.
        (await eve.SendJsonAsync(HttpMethod.Get, $"/api/v1/folders/{_board.Id}/access")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await eve.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_board.Id}/access/users/{vi}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The folder share dialog is on the folder's page for people who manage it.
        var page = await eve.OpenAsync($"/?folder={_company.Id}");
        page.QuerySelector("#share-folder").Should().NotBeNull();
        page.QuerySelector("#folder-share-dialog #folder-share-person").Should().NotBeNull();
        page.QuerySelectorAll("#folder-share-permission option").Select(o => o.GetAttribute("value")).Should().Equal("View", "Comment", "Edit", "Manage");
    }

    [Fact]
    public async Task Guests_see_only_what_is_shared_with_them()
    {
        using var olive = await SignInAsync(Olive);
        await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_expenses.Id}/tags", new { tags = new[] { "Finance" } });
        await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_q3.Id}/tags", new { tags = new[] { "Board" } });
        var secret = await _factory.CreateGuideAsync(Olive, "Layoffs", _company.Id);
        await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{secret.Id}/tags", new { tags = new[] { "Restructuring" } });

        using var gus = await SignInAsync(Gus);

        // v0.5 acceptance criterion 3: a Guest's home is "Shared with you"; the library, its search and the member
        // list answer 404, in the browser and in the API.
        var landing = await gus.GetAsync("/");
        TestBrowser.Location(landing).Should().Be("/w/acme/shared", "a Guest lands on what is shared with them");
        var home = await gus.OpenAsync("/");
        home.QuerySelector("#shared-empty")!.TextContent.Should().Contain("Nothing is shared with you yet");
        home.QuerySelector("#folder-tree").Should().BeNull();
        home.QuerySelector("#guest-note").Should().NotBeNull();
        home.QuerySelector("#nav-shared")!.GetAttribute("href").Should().Be("/w/acme/shared");
        home.QuerySelectorAll("a[href='/w/acme']").Should().BeEmpty("nothing links a Guest to the library");
        foreach (var url in new[] { "/w/acme", "/w/acme?q=minutes", "/w/acme?view=favourites", "/w/acme/trash", "/w/acme/members", "/w/acme/teams" })
        {
            (await gus.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
        }

        foreach (var url in new[] { "/api/v1/guides", "/api/v1/guides?q=minutes", "/api/v1/pages", "/api/v1/folders", "/api/v1/workspace/members", "/api/v1/workspace/teams", "/api/v1/share-candidates?q=", "/api/v1/access-candidates?q=" })
        {
            (await gus.SendJsonAsync(HttpMethod.Get, url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
        }

        (await JsonAsync(gus, "/api/v1/tags")).GetArrayLength().Should().Be(0);

        var gusId = await _factory.UserIdAsync(Gus);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_expenses.Id}/access/users/{gusId}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{_minutes.Id}/access/users/{gusId}", new { level = "Comment" })).StatusCode.Should().Be(HttpStatusCode.OK);

        home = await gus.OpenAsync("/w/acme/shared");
        home.QuerySelectorAll("#guide-list .card-title").Select(t => t.TextContent.Trim()).Should().BeEquivalentTo("Expenses", "Q3 minutes");
        home.QuerySelector("#folder-tree").Should().BeNull("Guests never see the folder tree");
        (await gus.GetAsync($"/w/acme?folder={_minutes.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await gus.SendJsonAsync(HttpMethod.Get, "/api/v1/folders")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await JsonAsync(gus, "/api/v1/tags")).EnumerateArray().Select(t => t.GetProperty("name").GetString()).Should().Equal("Board", "Finance");
        (await gus.SendJsonAsync(HttpMethod.Get, "/api/v1/guides?q=minutes")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a Guest has no search, even of what is shared with them");
        (await gus.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_q3.Id}")).StatusCode.Should().Be(HttpStatusCode.OK, "what is shared opens");
        (await gus.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{secret.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // No member list, no way to share, no folders.
        (await gus.GetAsync("/w/acme/members")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await gus.SendJsonAsync(HttpMethod.Get, "/api/v1/share-candidates?q=")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await gus.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_expenses.Id}/access/candidates?q=")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await gus.SendJsonAsync(HttpMethod.Get, $"/api/v1/folders/{_minutes.Id}/access/candidates?q=")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await gus.SendJsonAsync(HttpMethod.Get, $"/api/v1/folders/{_board.Id}/access")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Admins_invite_guests()
    {
        using var olive = new TestBrowser(_factory);
        (await olive.SignInAsync(Olive)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var members = await olive.OpenAsync("/Workspace/Members");
        members.QuerySelectorAll("select[name='Invite.Role'] option").Select(o => o.GetAttribute("value")).Should().EndWith("Guest");

        var link = await olive.InviteAsync(_factory, "visitor@partner.example", WorkspaceRole.Guest);
        using var visitor = await _factory.AcceptAsNewUserAsync(link, "Val Visitor");
        var home = await visitor.OpenAsync("/");
        home.QuerySelector("#shared-empty")!.TextContent.Should().Contain("Nothing is shared with you yet");
        home.Body!.TextContent.Should().Contain("Signed in as Val Visitor (Guest)");
        (await _factory.QueryAsync(db => db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == _acme && m.Role == WorkspaceRole.Guest, Ct))).Should().Be(2);
    }

    private async Task<TestBrowser> SignInAsync(string email)
    {
        var browser = new TestBrowser(_factory);
        (await browser.SignInAsync(email)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        return browser;
    }

    private async Task<Guid> CreateTeamAsync(string name, params string[] members)
    {
        var ids = new List<Guid>();
        foreach (var email in members)
        {
            ids.Add(await _factory.UserIdAsync(email));
        }

        var team = new Team { WorkspaceId = _acme, Name = name, CreatedUtc = DateTime.UtcNow, CreatedByUserId = _olive };
        await GuideData.ExecuteAsync(_factory, db =>
        {
            db.Teams.Add(team);
            db.TeamMembers.AddRange(ids.Select(id => new TeamMember { TeamId = team.Id, UserId = id, AddedUtc = DateTime.UtcNow }));
            return Task.CompletedTask;
        });
        return team.Id;
    }

    private Task<Guid> TeamIdAsync(string name) =>
        _factory.QueryAsync(db => db.Teams.Where(t => t.Name == name).Select(t => t.Id).SingleAsync(Ct));

    private static async Task<JsonElement> JsonAsync(TestBrowser browser, string url)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, url);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    /// <summary>The folders someone sees in the tree, by name, with their level.</summary>
    private static async Task<Dictionary<string, string>> FolderLevelsAsync(TestBrowser browser) =>
        (await JsonAsync(browser, "/api/v1/folders")).EnumerateArray()
            .ToDictionary(f => f.GetProperty("name").GetString()!, f => f.GetProperty("permission").GetString()!);

    private static async Task<List<string>> InheritedAsync(TestBrowser browser, string url) =>
        [.. (await JsonAsync(browser, url)).GetProperty("inherited").EnumerateArray()
            .Select(i => $"{i.GetProperty("name").GetString()} {i.GetProperty("level").GetString()} from {(i.GetProperty("folderName").GetString() ?? "?")}")];

    private static async Task ExpectRefusedAsync(TestBrowser browser, string url, string level, string message)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Put, url, new { level });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, url);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString().Should().Be(message);
    }
}
