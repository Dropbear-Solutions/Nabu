using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Pages;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// Class fixture for USR-08: the owner of "Acme" signed in, the extension allowed, Microsoft sign-in (fake handler) with
/// the Contoso tenant joining Acme as Editors, and a second workspace "Globex" with an owner of its own.
/// </summary>
public sealed class DeactivationFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string OwnerEmail = "owner@example.com";

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public FakeMicrosoftAccounts Microsoft { get; private set; } = null!;

    public TestBrowser Owner { get; private set; } = null!;

    public Guid OwnerId { get; private set; }

    public Guid AcmeId { get; private set; }

    public Guid GlobexId { get; private set; }

    public async ValueTask InitializeAsync()
    {
        Factory.AllowExtension();
        Microsoft = Factory.UseMicrosoft();
        Factory.Settings["Authentication:Microsoft:DefaultRole"] = "Editor";
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory, OwnerEmail, "Acme");
        await MicrosoftData.BindTenantAsync(Factory, "Acme", FakeMicrosoft.Contoso);
        OwnerId = await Factory.UserIdAsync(OwnerEmail);
        AcmeId = await Factory.WorkspaceIdAsync("Acme");
        await Factory.CreateOwnerOfNewWorkspaceAsync("gil@globex.example", "Globex");
        GlobexId = await Factory.WorkspaceIdAsync("Globex");
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>
/// USR-08 (ADR 0035): a deactivated member has no access at all to the workspace from that moment, on every surface;
/// their content goes to the member chosen, with the permissions that go with it; their account is deactivated (sign-in
/// refused, sessions and extension tokens revoked) only when they have no other active membership; it is all audited;
/// and the rules of every member change apply. Reactivation gives the membership and the account back.
/// </summary>
public sealed class DeactivationTests(DeactivationFixture app) : IClassFixture<DeactivationFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Deactivating_someone_in_their_only_workspace_closes_every_way_in_at_once()
    {
        var (deeId, dee) = await app.Factory.SignedInMemberAsync(app.AcmeId, "dee@example.com", WorkspaceRole.Editor);
        using var browser = dee;
        var guide = await app.Factory.CreateGuideAsync("dee@example.com", "Dee's expenses");
        var (access, refresh) = await app.Factory.ExtensionSignInAsync(dee);
        var image = await app.Factory.FlattenedUrlAsync(guide.ImageStepId, MediaAudience.ForUser(deeId));
        var cookies = dee.Cookies.GetCookieHeader(TestBrowser.BaseAddress);

        // Before: pages, the API by cookie and by token (with and without the workspace header), images and the hubs.
        (await app.Factory.WithCookiesAsync(cookies, HttpMethod.Get, "/w/acme")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.WithCookiesAsync(cookies, HttpMethod.Get, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.WithCookiesAsync(cookies, HttpMethod.Get, image)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.WithCookiesAsync(cookies, HttpMethod.Post, "/hubs/exports/negotiate?negotiateVersion=1")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.BearerGetAsync(access, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.BearerGetAsync(access, "/api/v1/guides", app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await app.Owner.DeactivateAsync(deeId, app.OwnerId);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await app.Owner.MembersPageMessagesAsync()).Should().Contain("dee was deactivated and can no longer sign in, as this was their only workspace. Olive Owner now has their guides and personal space.");

        // The very same session and tokens, at once: no page, no API, no image, no hub.
        var home = await app.Factory.WithCookiesAsync(cookies, HttpMethod.Get, "/w/acme");
        TestBrowser.Location(home).Should().StartWith("/Account/Login");
        home.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith("__Host-nabu=;", StringComparison.Ordinal), "the rejected cookie is deleted");
        TestBrowser.Location(await app.Factory.WithCookiesAsync(cookies, HttpMethod.Get, $"/guides/{guide.Id}")).Should().StartWith("/Account/Login");
        (await app.Factory.WithCookiesAsync(cookies, HttpMethod.Get, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.WithCookiesAsync(cookies, HttpMethod.Get, "/api/v1/guides", app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.WithCookiesAsync(cookies, HttpMethod.Get, image)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Factory.WithCookiesAsync(cookies, HttpMethod.Post, "/hubs/exports/negotiate?negotiateVersion=1")).StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await app.Factory.BearerGetAsync(access, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.BearerGetAsync(access, "/api/v1/guides", app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // The extension cannot get new tokens, and everything it had is revoked.
        var refreshed = await app.Factory.RefreshAsync(refresh);
        refreshed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refreshed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error").GetString().Should().Be("invalid_grant");
        (await app.Factory.ExtensionStatusesAsync(deeId)).Should().NotBeEmpty().And.OnlyContain(s => s == "revoked");

        (await app.Factory.MembershipAsync(app.AcmeId, deeId))!.DeactivatedUtc.Should().NotBeNull();
        (await app.Factory.AccountAsync(deeId)).DeactivatedUtc.Should().NotBeNull("it was their only workspace");
    }

    [Fact]
    public async Task A_deactivated_account_cannot_sign_in_with_a_password_or_Microsoft()
    {
        var (doraId, dora) = await app.Factory.SignedInMemberAsync(app.AcmeId, "dora@example.com", WorkspaceRole.Viewer);
        dora.Dispose();
        using var mike = new TestBrowser(app.Factory);
        var microsoftUser = FakeMicrosoftUser.In(FakeMicrosoft.Contoso, "mike@contoso.com", "Mike");
        await mike.SignInWithMicrosoftAsync(app.Microsoft, microsoftUser);
        var mikeId = await app.Factory.UserIdAsync("mike@contoso.com");

        (await app.Owner.DeactivateAsync(doraId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await app.Owner.DeactivateAsync(mikeId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // The right password: refused, and told why. A wrong one: the usual message, which tells nothing.
        using var browser = new TestBrowser(app.Factory);
        var signIn = await browser.SignInAsync("dora@example.com");
        signIn.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await signIn.Content.ReadAsStringAsync(Ct));
        page.QuerySelector("#account-deactivated")!.TextContent.Should().Contain("Your account has been deactivated");
        TestBrowser.Location(await browser.GetAsync("/")).Should().StartWith("/Account/Login");
        var wrong = await browser.SignInAsync("dora@example.com", "Wrong-Password-99");
        var wrongPage = await wrong.Content.ReadAsStringAsync(Ct);
        wrongPage.Should().NotContain("deactivated").And.Contain("The email address or password is incorrect");
        (await app.Factory.AccountAsync(doraId)).AccessFailedCount.Should().Be(1, "wrong passwords still count towards the lockout");

        // Microsoft: refused too, and the person is not joined to the tenant's workspace again.
        using var again = new TestBrowser(app.Factory);
        await again.SignInWithMicrosoftAsync(app.Microsoft, microsoftUser);
        again.PageUrl.Should().StartWith("/Account/ExternalLogin");
        again.Page!.QuerySelector("#microsoft-sign-in-message")!.TextContent.Should().Contain("Your account has been deactivated");
        (await again.MeAsync()).Should().BeNull();
        (await app.Factory.MembershipAsync(app.AcmeId, mikeId))!.DeactivatedUtc.Should().NotBeNull();

        var failures = (await app.Factory.AuditAsync(doraId)).Where(e => e.Action == "user.sign_in_failed").ToList();
        failures.Select(e => e.Details["reason"]).Should().Contain(["deactivated", "invalid_credentials"]);
        (await app.Factory.AuditAsync(mikeId)).Should().Contain(e => e.Action == "user.sign_in_failed" && e.Details["reason"] == "deactivated" && e.Details["method"] == "microsoft");
    }

    [Fact]
    public async Task Someone_still_active_in_another_workspace_keeps_their_account_but_nothing_of_this_one()
    {
        var (patId, pat) = await app.Factory.SignedInMemberAsync(app.AcmeId, "pat@example.com", WorkspaceRole.Editor);
        using var browser = pat;
        await app.Factory.JoinAsync(app.GlobexId, patId, WorkspaceRole.Viewer);
        var guide = await app.Factory.CreateGuideAsync("pat@example.com", "Pat's onboarding");
        var link = await app.Owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Workspace" });
        link.IsSuccessStatusCode.Should().BeTrue(await link.Content.ReadAsStringAsync(Ct));
        var linkUrl = new Uri((await link.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("url").GetString()!).PathAndQuery;
        var (access, _) = await app.Factory.ExtensionSignInAsync(pat);
        var image = await app.Factory.FlattenedUrlAsync(guide.ImageStepId, MediaAudience.ForUser(patId));
        (await pat.GetAsync(linkUrl)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await pat.GetAsync(image)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await app.Owner.DeactivateAsync(patId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // The account and its sessions go on, in Globex only.
        (await app.Factory.AccountAsync(patId)).DeactivatedUtc.Should().BeNull("Pat is still active in Globex");
        var me = await pat.MeAsync();
        me!.Workspaces.Should().ContainSingle().Which.Name.Should().Be("Globex");
        (await pat.GetAsync("/w/globex")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await pat.ApiGetAsync("/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.BearerGetAsync(access, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ExtensionStatusesAsync(patId)).Should().Contain("valid", "the extension still works for Globex");

        // Acme, by name or not, through the cookie or the token: nothing.
        (await pat.ApiGetAsync("/api/v1/guides", app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.BearerGetAsync(access, "/api/v1/guides", app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await pat.ApiGetAsync($"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Factory.BearerGetAsync(access, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await pat.GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await pat.GetAsync(image)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await pat.GetAsync(linkUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a workspace link opens only for members");

        // Choosing Acme as the current workspace changes nothing.
        await pat.OpenAsync("/");
        await pat.PostAsync("/Account/SwitchWorkspace", new Dictionary<string, string?> { ["workspaceId"] = app.AcmeId.ToString() });
        (await pat.MeAsync())!.Workspaces.Select(w => w.Name).Should().Equal("Globex");
        (await pat.ApiGetAsync("/api/v1/folders")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.LevelAsync(patId, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.None);

        var entry = (await app.Factory.AuditAsync(patId)).Single(e => e.Action == "member.deactivated");
        entry.Details["account"].Should().Be("active");
    }

    [Fact]
    public async Task Their_content_goes_to_the_receiver_and_nobody_else_gains_or_loses_anything()
    {
        var acme = app.AcmeId;
        var (danId, dan) = await app.Factory.SignedInMemberAsync(acme, "dan@example.com", WorkspaceRole.Editor);
        dan.Dispose();
        var ruiId = await app.Factory.AddMemberAsync(acme, "rui@example.com", WorkspaceRole.Editor);
        var vicId = await app.Factory.AddMemberAsync(acme, "vic@example.com", WorkspaceRole.Viewer);
        var eveId = await app.Factory.AddMemberAsync(acme, "eve@example.com", WorkspaceRole.Editor);

        // Dan's personal space with a guide and a folder of plans shared with Vic, a folder he made in the open library,
        // a guide in the trash, a share from Olive, a team, a favourite and a recording still being generated.
        var checklist = await app.Factory.CreateGuideAsync("dan@example.com", "Dan's checklist");
        var space = (await app.Factory.PersonalSpaceAsync(acme, danId))!;
        var plans = await app.Factory.MakeFolderAsync(acme, danId, WorkspaceRole.Editor, "Plans", space.Id);
        var plan = await app.Factory.CreateGuideAsync("dan@example.com", "Q3 plan", plans);
        await app.Factory.GrantAsync(acme, ItemRef.Folder(plans), vicId, AccessLevel.View, danId);
        await app.Factory.GrantAsync(acme, ItemRef.Folder(plans), ruiId, AccessLevel.View, danId);
        var handbook = await app.Factory.MakeFolderAsync(acme, danId, WorkspaceRole.Editor, "Team handbook");
        var onboarding = await app.Factory.CreateGuideAsync("dan@example.com", "Onboarding", handbook);
        var old = await app.Factory.CreateGuideAsync("dan@example.com", "Old notes");
        await app.Factory.TrashGuideAsync(old.Id, danId);
        var olives = await app.Factory.CreateGuideAsync(DeactivationFixture.OwnerEmail, "Olive's budget");
        await app.Factory.ShareAsync(olives.Id, "dan@example.com", SharePermission.View);

        // PAG-01 (ADR 0059): a page in his personal space and one in the handbook.
        var runbook = await app.Factory.CreatePageAsync(acme, danId, "Dan's runbook");
        var overview = await app.Factory.CreatePageAsync(acme, danId, "Handbook overview", handbook);
        var recording = new Recording { WorkspaceId = acme, UserId = danId, Status = RecordingStatus.Generating, StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow };
        await GuideData.ExecuteAsync(app.Factory, db =>
        {
            var team = new Team { WorkspaceId = acme, Name = "Support", CreatedUtc = DateTime.UtcNow, CreatedByUserId = app.OwnerId };
            db.Teams.Add(team);
            db.TeamMembers.Add(new TeamMember { TeamId = team.Id, UserId = danId, AddedUtc = DateTime.UtcNow });
            db.Favourites.Add(new Favourite { UserId = danId, ItemType = ItemType.Guide, ItemId = olives.Id, CreatedUtc = DateTime.UtcNow });
            db.Recordings.Add(recording);
            return Task.CompletedTask;
        });

        (await app.Owner.DeactivateAsync(danId, ruiId)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await app.Owner.MembersPageMessagesAsync()).Should().Contain("dan was deactivated and can no longer sign in, as this was their only workspace. rui now has their guides and personal space.");

        // Rui owns every guide Dan owned, the one in the trash included.
        foreach (var id in new[] { checklist.Id, plan.Id, onboarding.Id, old.Id })
        {
            (await app.Factory.GuideRowAsync(id)).OwnerId.Should().Be(ruiId);
        }

        (await app.Factory.GuideRowAsync(olives.Id)).OwnerId.Should().Be(app.OwnerId);

        // And every page: the one in his space moves with it, and stays as private as it was.
        foreach (var id in new[] { runbook, overview })
        {
            (await app.Factory.QueryAsync(db => db.Pages.SingleAsync(p => p.Id == id, Ct))).OwnerId.Should().Be(ruiId);
            (await app.Factory.LevelAsync(ruiId, ItemRef.Page(id))).Should().Be(AccessLevel.Manage);
            (await app.Factory.LevelAsync(danId, ItemRef.Page(id))).Should().Be(AccessLevel.None);
        }

        (await app.Factory.LevelAsync(eveId, ItemRef.Page(runbook))).Should().Be(AccessLevel.None);
        (await app.Factory.LevelAsync(eveId, ItemRef.Page(overview))).Should().Be(AccessLevel.View, "the handbook is in the open library");

        // Dan's space is now a Restricted folder named after him inside Rui's, its paths and boundaries rewritten.
        var ruiSpace = (await app.Factory.PersonalSpaceAsync(acme, ruiId))!;
        var moved = await app.Factory.FolderAsync(space.Id);
        moved.Kind.Should().Be(FolderKind.Shared);
        moved.OwnerUserId.Should().BeNull();
        moved.Name.Should().Be("dan");
        moved.IsRestricted.Should().BeTrue();
        moved.ParentId.Should().Be(ruiSpace.Id);
        moved.Path.Should().Be(Folder.PathFor(ruiSpace.Path, space.Id));
        moved.BoundaryPath.Should().Be(moved.Path);
        var movedPlans = await app.Factory.FolderAsync(plans);
        movedPlans.Path.Should().Be(Folder.PathFor(moved.Path, plans));
        movedPlans.BoundaryPath.Should().Be(moved.Path);
        (await app.Factory.PersonalSpaceAsync(acme, danId)).Should().BeNull("a personal space is made again only if Dan comes back");

        // Through the permission service: Rui manages all of it; Vic keeps exactly what Dan had shared with him;
        // another Editor still sees nothing private; Dan has nothing.
        foreach (var item in new[] { ItemRef.Guide(checklist.Id), ItemRef.Guide(plan.Id), ItemRef.Guide(onboarding.Id), ItemRef.Folder(space.Id), ItemRef.Folder(plans), ItemRef.Folder(handbook) })
        {
            (await app.Factory.LevelAsync(ruiId, item)).Should().Be(AccessLevel.Manage, $"Rui received {item}");
        }

        (await app.Factory.LevelIgnoringTrashAsync(ruiId, ItemRef.Guide(old.Id))).Should().Be(AccessLevel.Manage, "Rui can restore or delete what Dan had put in the trash");
        (await app.Factory.LevelAsync(vicId, ItemRef.Folder(plans))).Should().Be(AccessLevel.View);
        (await app.Factory.LevelAsync(vicId, ItemRef.Guide(plan.Id))).Should().Be(AccessLevel.View);
        (await app.Factory.LevelAsync(vicId, ItemRef.Guide(checklist.Id))).Should().Be(AccessLevel.None);
        (await app.Factory.LevelAsync(vicId, ItemRef.Folder(space.Id))).Should().Be(AccessLevel.None);
        (await app.Factory.LevelAsync(eveId, ItemRef.Guide(checklist.Id))).Should().Be(AccessLevel.None);
        (await app.Factory.LevelAsync(eveId, ItemRef.Guide(plan.Id))).Should().Be(AccessLevel.None);
        (await app.Factory.LevelAsync(eveId, ItemRef.Guide(onboarding.Id))).Should().Be(AccessLevel.View, "the handbook is in the open library");
        (await app.Factory.LevelAsync(eveId, ItemRef.Folder(handbook))).Should().Be(AccessLevel.View);
        (await app.Factory.LevelAsync(app.OwnerId, ItemRef.Guide(checklist.Id))).Should().Be(AccessLevel.Manage);
        foreach (var item in new[] { ItemRef.Guide(checklist.Id), ItemRef.Guide(onboarding.Id), ItemRef.Guide(olives.Id), ItemRef.Folder(handbook) })
        {
            (await app.Factory.LevelAsync(danId, item)).Should().Be(AccessLevel.None);
        }

        // Grants: Rui's View on the plans became Manage; Dan's share from Olive and his team are gone; his favourite stays.
        (await app.Factory.GrantsOfAsync(acme, danId)).Should().BeEmpty();
        var ruis = await app.Factory.GrantsOfAsync(acme, ruiId);
        ruis.Where(g => g.ItemId == plans || g.ItemId == space.Id || g.ItemId == handbook).Should().HaveCount(3).And.OnlyContain(g => g.Level == AccessLevel.Manage);
        (await app.Factory.GrantsOfAsync(acme, vicId)).Should().ContainSingle(g => g.ItemId == plans).Which.Level.Should().Be(AccessLevel.View);
        (await app.Factory.QueryAsync(db => db.TeamMembers.AnyAsync(m => m.UserId == danId, Ct))).Should().BeFalse();
        (await app.Factory.QueryAsync(db => db.Favourites.AnyAsync(f => f.UserId == danId, Ct))).Should().BeTrue();
        (await app.Factory.QueryAsync(db => db.Recordings.SingleAsync(r => r.Id == recording.Id, Ct))).UserId.Should().Be(ruiId, "its guide will be Rui's");

        // Rui sees it all in his library, inside his personal space.
        using var rui = new TestBrowser(app.Factory);
        (await rui.SignInAsync("rui@example.com")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var tree = await (await rui.ApiGetAsync("/api/v1/folders")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        tree.EnumerateArray().Should().Contain(f => f.GetProperty("id").GetGuid() == space.Id && f.GetProperty("parentId").GetGuid() == ruiSpace.Id);

        // The reassignment's log, and the move of the space in the folder's own history.
        (await app.Factory.AuditAsync(space.Id)).Should().ContainSingle(e => e.Action == "folder.moved").Which.Details["to"].Should().Be(ruiSpace.Id.ToString());
        var entry = (await app.Factory.AuditAsync(danId)).Single(e => e.Action == "member.deactivated");
        entry.WorkspaceId.Should().Be(acme);
        entry.ActorUserId.Should().Be(app.OwnerId);
        entry.TargetType.Should().Be("User");
        entry.Details.Should().Contain(new Dictionary<string, string>
        {
            ["role"] = "Editor",
            ["receiverUserId"] = ruiId.ToString(),
            ["guides"] = "4",
            ["pages"] = "2",
            ["personalSpaceId"] = space.Id.ToString(),
            ["folders"] = "2",
            ["grantsTransferred"] = "3",
            ["grantsRemoved"] = "1",
            ["teamsLeft"] = "1",
            ["recordings"] = "1",
            ["invitationsWithdrawn"] = "0",
            ["account"] = "deactivated",
        });
    }

    [Fact]
    public async Task Invitations_a_deactivated_admin_sent_are_withdrawn_and_their_bulk_actions_stop()
    {
        var (adaId, ada) = await app.Factory.SignedInMemberAsync(app.AcmeId, "adele@example.com", WorkspaceRole.Admin);
        using var admin = ada;
        var link = await ada.InviteAsync(app.Factory, "friend@elsewhere.example", WorkspaceRole.Editor);
        var guide = await app.Factory.CreateGuideAsync(DeactivationFixture.OwnerEmail, "Shared runbook");
        var bulkId = (await ada.QueueBulkAsync(new { action = "tag", guideIds = new[] { guide.Id }, tag = "Later" })).Id;

        (await app.Owner.DeactivateAsync(adaId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        using var friend = new TestBrowser(app.Factory);
        (await friend.OpenAsync(link)).QuerySelector("h1")!.TextContent.Should().Be("This invitation is no longer valid");
        var bulk = await app.Factory.QueryAsync(db => db.BulkActions.AsNoTracking().SingleAsync(a => a.Id == bulkId, Ct));
        bulk.Status.Should().Be(BulkActionStatus.Failed);
        await app.Factory.RunJobsAsync();
        (await app.Factory.QueryAsync(db => db.ItemTags.AnyAsync(t => t.ItemId == guide.Id, Ct))).Should().BeFalse("the bulk action stopped before it reached the guide");
        (await app.Factory.AuditAsync(adaId)).Single(e => e.Action == "member.deactivated").Details["invitationsWithdrawn"].Should().Be("1");
        (await app.Factory.AuditAsync(bulkId)).Should().ContainSingle(e => e.Action == "bulk.finished" && e.Details["status"] == "Failed");
    }

    [Fact]
    public async Task A_personal_space_too_deep_to_move_stays_at_the_top_level_for_the_receiver()
    {
        var (deepId, deep) = await app.Factory.SignedInMemberAsync(app.AcmeId, "deep@example.com", WorkspaceRole.Editor);
        deep.Dispose();
        var guide = await app.Factory.CreateGuideAsync("deep@example.com", "Deep guide");
        var space = (await app.Factory.PersonalSpaceAsync(app.AcmeId, deepId))!;
        var parent = space;
        for (var level = 2; level <= Folder.MaxDepth; level++)
        {
            parent = await app.Factory.CreateFolderAsync(app.AcmeId, deepId, $"Level {level}", parent);
        }

        (await app.Owner.DeactivateAsync(deepId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        var kept = await app.Factory.FolderAsync(space.Id);
        kept.ParentId.Should().BeNull("one level deeper would break the depth limit");
        kept.Path.Should().Be(space.Path);
        kept.Kind.Should().Be(FolderKind.Shared);
        kept.Name.Should().Be("deep");
        (await app.Factory.LevelAsync(app.OwnerId, ItemRef.Folder(space.Id))).Should().Be(AccessLevel.Manage);
        (await app.Factory.GrantsOfAsync(app.AcmeId, app.OwnerId)).Should().Contain(g => g.ItemId == space.Id && g.Level == AccessLevel.Manage);
        (await app.Factory.GuideRowAsync(guide.Id)).OwnerId.Should().Be(app.OwnerId);
    }

    [Fact]
    public async Task Owners_and_admins_deactivate_under_the_rules_of_every_member_change()
    {
        var acme = app.AcmeId;
        var (adaId, ada) = await app.Factory.SignedInMemberAsync(acme, "ada@example.com", WorkspaceRole.Admin);
        using var admin = ada;
        var (eliId, eli) = await app.Factory.SignedInMemberAsync(acme, "eli@example.com", WorkspaceRole.Editor);
        using var editor = eli;
        var vinId = await app.Factory.AddMemberAsync(acme, "vin@example.com", WorkspaceRole.Viewer);
        var otherOwnerId = await app.Factory.AddMemberAsync(acme, "bo@example.com", WorkspaceRole.Owner);
        var outsiderId = await app.Factory.CreateOwnerOfNewWorkspaceAsync("out@initech.example", "Initech");

        // The admin sees Deactivate for the editor but not for the owners or themselves.
        await ada.OpenAsync("/Workspace/Members");
        ada.Page!.QuerySelectorAll("[data-bs-target='#deactivate-dialog']").Select(b => b.GetAttribute("data-member-id"))
            .Should().Contain(eliId.ToString()).And.NotContain([app.OwnerId.ToString(), otherOwnerId.ToString(), adaId.ToString()]);
        ada.Page.QuerySelectorAll("#deactivate-receiver option").Select(o => o.GetAttribute("value"))
            .Should().Contain([adaId.ToString(), eliId.ToString(), app.OwnerId.ToString()]).And.NotContain(vinId.ToString(), "Viewers cannot own guides");

        // Hand-crafted posts are refused by the service too.
        async Task<string> RefusedAsync(TestBrowser browser, Guid userId, Guid receiverId)
        {
            (await browser.DeactivateAsync(userId, receiverId)).StatusCode.Should().Be(HttpStatusCode.Redirect);
            return await browser.MembersPageMessagesAsync();
        }

        (await RefusedAsync(ada, app.OwnerId, adaId)).Should().Contain("Only an owner can change another owner.");
        (await RefusedAsync(ada, adaId, eliId)).Should().Contain("You can't change your own membership.");
        (await RefusedAsync(ada, eliId, vinId)).Should().Contain("Choose an active editor, admin or owner of this workspace to receive");
        (await RefusedAsync(ada, eliId, outsiderId)).Should().Contain("Choose an active editor, admin or owner of this workspace to receive");
        (await RefusedAsync(ada, eliId, eliId)).Should().Contain("Choose someone else to receive their guides and personal space.");
        (await RefusedAsync(ada, outsiderId, adaId)).Should().Contain("That person is not a member of this workspace.");
        (await app.Factory.MembershipAsync(acme, app.OwnerId))!.DeactivatedUtc.Should().BeNull();
        (await app.Factory.MembershipAsync(acme, eliId))!.DeactivatedUtc.Should().BeNull();

        // Editors cannot do it at all.
        await eli.OpenAsync("/");
        var forbidden = await eli.PostAsync("/w/acme/members?handler=Deactivate", new Dictionary<string, string?> { ["userId"] = vinId.ToString(), ["receiverId"] = eliId.ToString() });
        TestBrowser.Location(forbidden).Should().StartWith("/Account/AccessDenied");
        (await app.Factory.MembershipAsync(acme, vinId))!.DeactivatedUtc.Should().BeNull();

        // An owner can deactivate another owner. Then the admin cannot bring that owner back, and nobody can give
        // content to them or change their role: a deactivated member is not a member.
        (await app.Owner.DeactivateAsync(otherOwnerId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await app.Factory.MembershipAsync(acme, otherOwnerId))!.DeactivatedUtc.Should().NotBeNull();
        await ada.OpenAsync("/Workspace/Members");
        ada.Page!.QuerySelector("#deactivated-members")!.TextContent.Should().Contain("bo@example.com");
        ada.Page.QuerySelectorAll("form[action*='handler=Reactivate']").Should().NotContain(f => f.Closest("tr")!.TextContent.Contains("bo@example.com"));
        await ada.PostAsync("/w/acme/members?handler=Reactivate", new Dictionary<string, string?> { ["userId"] = otherOwnerId.ToString() });
        (await ada.MembersPageMessagesAsync()).Should().Contain("Only an owner can change another owner.");
        (await RefusedAsync(ada, eliId, otherOwnerId)).Should().Contain("Choose an active editor, admin or owner of this workspace to receive");
        await app.Owner.OpenAsync("/Workspace/Members");
        await app.Owner.PostAsync("/w/acme/members?handler=ChangeRole", new Dictionary<string, string?> { ["userId"] = otherOwnerId.ToString(), ["role"] = "Viewer" });
        (await app.Owner.MembersPageMessagesAsync()).Should().Contain("That person is not a member of this workspace.");
        (await app.Factory.MembershipAsync(acme, otherOwnerId))!.Role.Should().Be(WorkspaceRole.Owner);
    }

    [Fact]
    public async Task Two_owners_deactivating_each_other_at_once_leave_one_active_owner()
    {
        // A workspace of its own with exactly two owners, so the fixture's owner is unaffected.
        var aId = await app.Factory.CreateOwnerOfNewWorkspaceAsync("ann@duo.example", "Duo");
        var duo = await app.Factory.WorkspaceIdAsync("Duo");
        var bId = await app.Factory.AddMemberAsync(duo, "ben@duo.example", WorkspaceRole.Owner);

        async Task<bool> DeactivateAsync(Guid actor, Guid target)
        {
            await using var scope = app.Factory.Services.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<MemberDeactivationService>().DeactivateAsync(duo, actor, target, actor, Ct);
            return result.Succeeded;
        }

        var results = await Task.WhenAll(DeactivateAsync(aId, bId), DeactivateAsync(bId, aId));

        results.Count(r => r).Should().Be(1);
        var owners = await app.Factory.QueryAsync(db => db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == duo && m.Role == WorkspaceRole.Owner, Ct));
        owners.Should().Be(1, "the filter counts active members only, and one owner is left");
    }

    [Fact]
    public async Task Reactivating_gives_back_the_role_and_the_account_but_the_content_stays_with_the_receiver()
    {
        var (raeId, rae) = await app.Factory.SignedInMemberAsync(app.AcmeId, "rae@example.com", WorkspaceRole.Editor);
        using var first = rae;
        var guide = await app.Factory.CreateGuideAsync("rae@example.com", "Rae's runbook");
        var oldSpace = (await app.Factory.PersonalSpaceAsync(app.AcmeId, raeId))!;
        var (access, _) = await app.Factory.ExtensionSignInAsync(rae);
        (await app.Owner.DeactivateAsync(raeId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // Listed apart from the members, with Reactivate.
        var page = await app.Owner.OpenAsync("/Workspace/Members");
        page.QuerySelector("#deactivated-members")!.TextContent.Should().Contain("rae@example.com");
        page.QuerySelectorAll("form[action*='handler=ChangeRole']").Should().NotContain(f => f.Closest("tr")!.TextContent.Contains("rae@example.com"));
        page.QuerySelector("#deactivated-heading")!.TextContent.Should().StartWith("Deactivated members (");

        var reactivated = await app.Owner.ReactivateAsync("rae@example.com");

        reactivated.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await app.Owner.MembersPageMessagesAsync()).Should().Contain("rae was reactivated and can sign in again.");
        var membership = (await app.Factory.MembershipAsync(app.AcmeId, raeId))!;
        membership.DeactivatedUtc.Should().BeNull();
        membership.Role.Should().Be(WorkspaceRole.Editor);
        (await app.Factory.AccountAsync(raeId)).DeactivatedUtc.Should().BeNull();

        // Rae signs in again and works as an Editor, in a new personal space. What she had stays with Olive, and the
        // extension signs in again: its old tokens stay revoked.
        using var again = new TestBrowser(app.Factory);
        (await again.SignInAsync("rae@example.com")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await again.MeAsync())!.Workspaces.Should().ContainSingle().Which.Role.Should().Be("Editor");
        (await app.Factory.GuideRowAsync(guide.Id)).OwnerId.Should().Be(app.OwnerId);
        (await app.Factory.LevelAsync(raeId, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.None, "it is in Olive's personal space now");
        var created = await again.SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new { title = "Fresh start" });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        (await app.Factory.PersonalSpaceAsync(app.AcmeId, raeId))!.Id.Should().NotBe(oldSpace.Id);
        (await app.Factory.BearerGetAsync(access, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.ExtensionSignInAsync(again)).Access.Should().NotBeNullOrEmpty();

        var entries = await app.Factory.AuditAsync(raeId);
        entries.Single(e => e.Action == "member.reactivated").Details.Should().Contain(new Dictionary<string, string> { ["role"] = "Editor", ["account"] = "reactivated" });
    }

    [Fact]
    public async Task An_invitation_never_brings_a_deactivated_member_back()
    {
        // Pia was invited, then joined another way (as Microsoft sign-in can), and is still a member of Globex.
        var link = await app.Owner.InviteAsync(app.Factory, "pia@example.com", WorkspaceRole.Editor);
        var (piaId, pia) = await app.Factory.SignedInMemberAsync(app.AcmeId, "pia@example.com", WorkspaceRole.Editor);
        using var browser = pia;
        await app.Factory.JoinAsync(app.GlobexId, piaId, WorkspaceRole.Editor);
        (await app.Owner.DeactivateAsync(piaId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // Accepting the old invitation does not reactivate her.
        await pia.OpenAsync(link);
        await pia.SubmitAndFollowAsync("form[action*='handler=Accept']");
        pia.Messages().Should().Contain("You were deactivated in this workspace. Ask one of its admins to reactivate you.");
        (await app.Factory.MembershipAsync(app.AcmeId, piaId))!.DeactivatedUtc.Should().NotBeNull();

        // A new invitation is refused: reactivating is the way back.
        await app.Owner.OpenAsync("/Workspace/Members");
        await app.Owner.SubmitAsync("form[action*='handler=Invite']", new Dictionary<string, string?> { ["Invite.Email"] = "pia@example.com", ["Invite.Role"] = "Viewer" });
        (await app.Owner.MembersPageMessagesAsync()).Should().Contain("pia@example.com is deactivated in this workspace. Reactivate them from the list of deactivated members.");
    }
}
