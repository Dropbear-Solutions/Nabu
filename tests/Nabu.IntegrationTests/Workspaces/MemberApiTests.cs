using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Notifications;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// EXT-01 (ADR 0064): the members, invitations and teams of a workspace through the API, for its Owners and Admins with
/// a token that has the <c>workspace:admin</c> scope, doing what the Members and Teams pages do with the same rules and
/// audit. Someone, an invitation or a team of another workspace answers 404; refusals are Problem Details with an error
/// for the field.
/// </summary>
public sealed class MemberApiTests(ApiKeyFixture app) : IClassFixture<ApiKeyFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_admin_token_lists_the_members_and_changes_their_roles()
    {
        var token = await app.Owner.CreateTokenAsync("People sync", ["workspace:admin"]);
        using var member = await app.Owner.AddMemberAsync(app.Factory, "api-role@example.com", WorkspaceRole.Viewer, "Rolf Role");
        var memberId = await app.Factory.UserIdAsync("api-role@example.com");
        var gilId = await app.Factory.UserIdAsync(ApiKeyFixture.GilEmail);

        var list = await (await app.Factory.ApiGetAsync(token, "/api/v1/workspace/members")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var entry = list.GetProperty("members").EnumerateArray().Should().ContainSingle(m => m.GetProperty("userId").GetGuid() == memberId).Which;
        entry.GetProperty("name").GetString().Should().Be("Rolf Role");
        entry.GetProperty("email").GetString().Should().Be("api-role@example.com");
        entry.GetProperty("role").GetString().Should().Be("Viewer");
        entry.GetProperty("joinedUtc").GetDateTime().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(10));
        list.GetProperty("members").EnumerateArray().Should().NotContain(m => m.GetProperty("userId").GetGuid() == gilId, "Gil is in Globex only");

        var changed = await app.Factory.ApiAsync(token, HttpMethod.Put, $"/api/v1/workspace/members/{memberId}/role", new { role = "Editor" });
        changed.StatusCode.Should().Be(HttpStatusCode.NoContent, await changed.Content.ReadAsStringAsync(Ct));
        (await app.Factory.MembershipAsync(app.AcmeId, memberId))!.Role.Should().Be(WorkspaceRole.Editor);
        (await app.Factory.AuditAsync(memberId)).Should().Contain(e => e.Action == "member.role_changed" && e.ActorUserId == app.OwnerId && e.Details["role"] == "Editor");

        var noRole = await app.Factory.ApiAsync(token, HttpMethod.Put, $"/api/v1/workspace/members/{memberId}/role", new { });
        noRole.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        noRole.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await noRole.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("role")[0].GetString().Should().Be("Choose a role.");
        var self = await app.Factory.ApiAsync(token, HttpMethod.Put, $"/api/v1/workspace/members/{app.OwnerId}/role", new { role = "Viewer" });
        self.StatusCode.Should().Be(HttpStatusCode.BadRequest, "nobody changes their own membership");
        (await self.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("role").GetArrayLength().Should().Be(1);
        (await app.Factory.MembershipAsync(app.AcmeId, app.OwnerId))!.Role.Should().Be(WorkspaceRole.Owner);

        (await app.Factory.ApiAsync(token, HttpMethod.Put, $"/api/v1/workspace/members/{gilId}/role", new { role = "Viewer" })).StatusCode.Should().Be(HttpStatusCode.NotFound, "Gil is not in Acme");
        (await app.Factory.ApiAsync(token, HttpMethod.Put, $"/api/v1/workspace/members/{Guid.NewGuid()}/role", new { role = "Viewer" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Factory.MembershipAsync(app.GlobexId, gilId))!.Role.Should().Be(WorkspaceRole.Owner);
    }

    [Fact]
    public async Task Only_owners_and_admins_with_the_admin_scope_reach_the_people_of_a_workspace()
    {
        string[] urls = ["/api/v1/workspace/members", "/api/v1/workspace/invitations", "/api/v1/workspace/teams"];
        var guidesOnly = await app.Owner.CreateTokenAsync("Everything but admin", ["guides:read", "guides:write", "sharing", "audit:read"]);
        using var editor = await app.Owner.AddMemberAsync(app.Factory, "api-editor@example.com", WorkspaceRole.Editor);
        var editorToken = await editor.CreateTokenAsync("Editor's script", ["workspace:admin"]);
        var key = await app.Owner.CreateKeyAsync("acme", "Directory sync", WorkspaceRole.Editor, ["workspace:admin"]);
        var adminKey = await app.Owner.CreateKeyAsync("acme", "Directory admin", WorkspaceRole.Admin, ["workspace:admin"]);

        foreach (var url in urls)
        {
            (await app.Factory.ApiGetAsync(guidesOnly, url)).StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{url} needs the workspace:admin scope");
            (await app.Factory.ApiGetAsync(editorToken, url)).StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{url} is for owners and admins");
            (await app.Factory.ApiGetAsync(key, url)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "an Editor key, whatever its scopes");
            (await app.Factory.ApiGetAsync(adminKey, url)).StatusCode.Should().Be(HttpStatusCode.OK, "SEC-08: an Admin key with the scope");
            (await app.Owner.ApiGetAsync(url, app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.OK, "the site's own pages are not limited by scopes");
        }

        var invited = await app.Factory.ApiAsync(editorToken, HttpMethod.Post, "/api/v1/workspace/invitations", new { email = "by-an-editor@example.com", role = "Admin" });
        invited.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        app.Factory.Outbox.AllTo("by-an-editor@example.com").Should().BeEmpty();
    }

    [Fact]
    public async Task Invitations_are_sent_listed_and_revoked_through_the_api()
    {
        var token = await app.Owner.CreateTokenAsync("Onboarding", ["workspace:admin"]);

        var sent = await app.Factory.ApiAsync(token, HttpMethod.Post, "/api/v1/workspace/invitations", new { email = "new.starter@example.com", role = "Editor" });
        sent.StatusCode.Should().Be(HttpStatusCode.Created, await sent.Content.ReadAsStringAsync(Ct));
        var invitation = await sent.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = invitation.GetProperty("id").GetGuid();
        sent.Headers.Location!.OriginalString.Should().Be($"/api/v1/workspace/invitations/{id}");
        invitation.GetProperty("email").GetString().Should().Be("new.starter@example.com");
        invitation.GetProperty("role").GetString().Should().Be("Editor");
        (invitation.GetProperty("expiresUtc").GetDateTime() - invitation.GetProperty("createdUtc").GetDateTime()).Should().Be(TimeSpan.FromDays(7));
        await app.Factory.RunJobsAsync();
        app.Factory.EmailsTo("new.starter@example.com", "invited you to Acme").Should().ContainSingle();
        (await app.Factory.AuditAsync(id)).Should().ContainSingle(e => e.Action == "member.invited" && e.ActorUserId == app.OwnerId);

        var pending = await (await app.Factory.ApiGetAsync(token, "/api/v1/workspace/invitations")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        pending.EnumerateArray().Should().ContainSingle(i => i.GetProperty("id").GetGuid() == id)
            .Which.GetProperty("invitedBy").GetString().Should().NotBeNullOrEmpty();

        var badEmail = await app.Factory.ApiAsync(token, HttpMethod.Post, "/api/v1/workspace/invitations", new { email = "not an address", role = "Viewer" });
        badEmail.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badEmail.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("email").GetArrayLength().Should().Be(1);
        var noRole = await app.Factory.ApiAsync(token, HttpMethod.Post, "/api/v1/workspace/invitations", new { email = "no.role@example.com" });
        (await noRole.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("role")[0].GetString().Should().Be("Choose a role.");

        // Globex's invitation is not Acme's to revoke.
        Guid globexInvitation;
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var workspaces = scope.ServiceProvider.GetRequiredService<WorkspaceService>();
            var gilId = await app.Factory.UserIdAsync(ApiKeyFixture.GilEmail);
            (await workspaces.InviteAsync(app.GlobexId, gilId, "globex.hire@example.com", WorkspaceRole.Viewer, Ct)).Succeeded.Should().BeTrue();
            globexInvitation = (await workspaces.GetPendingInvitationsAsync(app.GlobexId, Ct)).Single(i => i.Email == "globex.hire@example.com").Id;
        }

        (await app.Factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/workspace/invitations/{globexInvitation}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/workspace/invitations/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/workspace/invitations/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "it is no longer pending");
        pending = await (await app.Factory.ApiGetAsync(token, "/api/v1/workspace/invitations")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        pending.EnumerateArray().Should().NotContain(i => i.GetProperty("id").GetGuid() == id);
        (await app.Factory.AuditAsync(id)).Should().Contain(e => e.Action == "invitation.revoked");
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<WorkspaceService>().GetPendingInvitationsAsync(app.GlobexId, Ct)).Should().Contain(i => i.Id == globexInvitation);
        }
    }

    [Fact]
    public async Task Teams_are_made_filled_renamed_and_deleted_through_the_api()
    {
        var token = await app.Owner.CreateTokenAsync("Team sync", ["workspace:admin"]);
        using var member = await app.Owner.AddMemberAsync(app.Factory, "api-team@example.com", WorkspaceRole.Editor, "Tess Team");
        var memberId = await app.Factory.UserIdAsync("api-team@example.com");

        var made = await app.Factory.ApiAsync(token, HttpMethod.Post, "/api/v1/workspace/teams", new { name = " Support " });
        made.StatusCode.Should().Be(HttpStatusCode.Created, await made.Content.ReadAsStringAsync(Ct));
        var team = await made.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var teamId = team.GetProperty("id").GetGuid();
        team.GetProperty("name").GetString().Should().Be("Support");
        made.Headers.Location!.OriginalString.Should().Be($"/api/v1/workspace/teams/{teamId}");
        var twice = await app.Factory.ApiAsync(token, HttpMethod.Post, "/api/v1/workspace/teams", new { name = "Support" });
        twice.StatusCode.Should().Be(HttpStatusCode.BadRequest, "team names are unique in a workspace");
        (await twice.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("name").GetArrayLength().Should().Be(1);

        (await app.Factory.ApiAsync(token, HttpMethod.Put, $"/api/v1/workspace/teams/{teamId}/members/{memberId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var listed = await (await app.Factory.ApiGetAsync(token, "/api/v1/workspace/teams")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        listed.EnumerateArray().Should().ContainSingle(t => t.GetProperty("id").GetGuid() == teamId)
            .Which.GetProperty("members").EnumerateArray()
            .Select(m => (m.GetProperty("userId").GetGuid(), m.GetProperty("name").GetString(), m.GetProperty("role").GetString()))
            .Should().Equal([(memberId, "Tess Team", "Editor")]);

        (await app.Factory.ApiAsync(token, HttpMethod.Patch, $"/api/v1/workspace/teams/{teamId}", new { name = "Customer support" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/workspace/teams/{teamId}/members/{memberId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        listed = await (await app.Factory.ApiGetAsync(token, "/api/v1/workspace/teams")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var renamed = listed.EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == teamId);
        renamed.GetProperty("name").GetString().Should().Be("Customer support");
        renamed.GetProperty("members").GetArrayLength().Should().Be(0);

        // Globex's team answers 404 to every change, and stays as it was.
        var gilId = await app.Factory.UserIdAsync(ApiKeyFixture.GilEmail);
        Guid globexTeam;
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var teams = scope.ServiceProvider.GetRequiredService<TeamService>();
            globexTeam = (await teams.CreateAsync(app.GlobexId, gilId, WorkspaceRole.Owner, "Globex support", Ct)).Value;
            (await teams.AddMemberAsync(app.GlobexId, gilId, WorkspaceRole.Owner, globexTeam, gilId, Ct)).Succeeded.Should().BeTrue();
        }

        (await app.Factory.ApiAsync(token, HttpMethod.Patch, $"/api/v1/workspace/teams/{globexTeam}", new { name = "Taken over" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Factory.ApiAsync(token, HttpMethod.Put, $"/api/v1/workspace/teams/{globexTeam}/members/{memberId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/workspace/teams/{globexTeam}/members/{gilId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/workspace/teams/{globexTeam}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        listed = await (await app.Factory.ApiGetAsync(token, "/api/v1/workspace/teams")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        listed.EnumerateArray().Should().NotContain(t => t.GetProperty("id").GetGuid() == globexTeam);
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var teams = scope.ServiceProvider.GetRequiredService<TeamService>();
            (await teams.ListAsync(app.GlobexId, Ct)).Should().ContainSingle(t => t.Id == globexTeam && t.Name == "Globex support");
            (await teams.MembersAsync(app.GlobexId, Ct))[globexTeam].Should().ContainSingle(p => p.UserId == gilId);
        }

        (await app.Factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/workspace/teams/{teamId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.AuditAsync(teamId)).Select(e => e.Action).Should().Equal("team.created", "team.member_added", "team.renamed", "team.member_removed", "team.deleted");
    }

    [Fact]
    public async Task Members_are_deactivated_and_reactivated_through_the_api()
    {
        var token = await app.Owner.CreateTokenAsync("Leavers", ["workspace:admin"]);
        using var leaver = await app.Owner.AddMemberAsync(app.Factory, "api-leaver@example.com", WorkspaceRole.Editor, "Lee Leaver");
        var leaverId = await app.Factory.UserIdAsync("api-leaver@example.com");
        var guide = await app.Factory.CreateGuideAsync("api-leaver@example.com", "Handing over");

        var noReceiver = await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{leaverId}/deactivate", new { });
        noReceiver.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await noReceiver.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("receiverId").GetArrayLength().Should().Be(1);
        var toThemselves = await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{leaverId}/deactivate", new { receiverId = leaverId });
        toThemselves.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var done = await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{leaverId}/deactivate", new { receiverId = app.OwnerId });
        done.StatusCode.Should().Be(HttpStatusCode.OK, await done.Content.ReadAsStringAsync(Ct));
        var outcome = await done.Content.ReadFromJsonAsync<JsonElement>(Ct);
        outcome.GetProperty("guidesHandedOver").GetInt32().Should().Be(1);
        outcome.GetProperty("accountDeactivated").GetBoolean().Should().BeTrue("Acme was their only workspace");
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var owner = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Guides.FindAsync([guide.Id], Ct);
            owner!.OwnerId.Should().Be(app.OwnerId);
        }

        var list = await (await app.Factory.ApiGetAsync(token, "/api/v1/workspace/members")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        list.GetProperty("members").EnumerateArray().Should().NotContain(m => m.GetProperty("userId").GetGuid() == leaverId);
        var gone = list.GetProperty("deactivated").EnumerateArray().Should().ContainSingle(m => m.GetProperty("userId").GetGuid() == leaverId).Which;
        gone.GetProperty("role").GetString().Should().Be("Editor");
        gone.GetProperty("deactivatedUtc").ValueKind.Should().Be(JsonValueKind.String);
        (await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{leaverId}/deactivate", new { receiverId = app.OwnerId })).StatusCode.Should().Be(HttpStatusCode.NotFound, "they are not an active member any more");

        (await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{leaverId}/reactivate")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{leaverId}/reactivate")).StatusCode.Should().Be(HttpStatusCode.NotFound, "they are active again");
        (await app.Factory.MembershipAsync(app.AcmeId, leaverId))!.DeactivatedUtc.Should().BeNull();
        (await app.Factory.AuditAsync(leaverId)).Select(e => e.Action).Should().Contain(["member.deactivated", "member.reactivated"]);

        var gilId = await app.Factory.UserIdAsync(ApiKeyFixture.GilEmail);
        (await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{gilId}/deactivate", new { receiverId = app.OwnerId })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Factory.MembershipAsync(app.GlobexId, gilId))!.DeactivatedUtc.Should().BeNull();
    }

    /// <summary>SEC-12 (ADR 0075): signing a member out everywhere through the API, as the Members page does.</summary>
    [Fact]
    public async Task Members_are_signed_out_everywhere_through_the_api()
    {
        var token = await app.Owner.CreateTokenAsync("Offboarding", ["workspace:admin"]);
        using var member = await app.Owner.AddMemberAsync(app.Factory, "api-signout@example.com", WorkspaceRole.Viewer);
        var memberId = await app.Factory.UserIdAsync("api-signout@example.com");
        (await member.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);

        var signedOut = await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{memberId}/sign-out");
        signedOut.StatusCode.Should().Be(HttpStatusCode.OK, await signedOut.Content.ReadAsStringAsync(Ct));
        (await signedOut.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("sessionsEnded").GetInt32().Should().Be(1);
        TestBrowser.Location(await member.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        (await app.Factory.MembershipAsync(app.AcmeId, memberId))!.DeactivatedUtc.Should().BeNull();
        (await app.Factory.AuditAsync(memberId)).Should().Contain(e => e.Action == "member.signed_out" && e.ActorUserId == app.OwnerId);

        var self = await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{app.OwnerId}/sign-out");
        self.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await self.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("userId")[0].GetString().Should().Be("To sign yourself out everywhere, use your Sessions page.");
        using var admin = await app.Owner.AddMemberAsync(app.Factory, "api-signout-admin@example.com", WorkspaceRole.Admin);
        var adminToken = await admin.CreateTokenAsync("Admin's script", ["workspace:admin"]);
        (await app.Factory.ApiAsync(adminToken, HttpMethod.Post, $"/api/v1/workspace/members/{app.OwnerId}/sign-out")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "an admin never signs an owner out");
        var gilId = await app.Factory.UserIdAsync(ApiKeyFixture.GilEmail);
        (await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/members/{gilId}/sign-out")).StatusCode.Should().Be(HttpStatusCode.NotFound, "Gil is not in Acme");
        var reader = await app.Owner.CreateTokenAsync("Reader", ["guides:read"]);
        (await app.Factory.ApiAsync(reader, HttpMethod.Post, $"/api/v1/workspace/members/{memberId}/sign-out")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
