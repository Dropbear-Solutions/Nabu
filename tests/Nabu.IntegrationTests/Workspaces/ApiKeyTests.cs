using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>Class fixture for SEC-08 keys: the owner of "Acme" signed in, and "Globex" with its owner Gil.</summary>
public sealed class ApiKeyFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string OwnerEmail = "owner@example.com";
    public const string GilEmail = "gil@globex.example";

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public TestBrowser Owner { get; private set; } = null!;

    public Guid OwnerId { get; private set; }

    public Guid AcmeId { get; private set; }

    public Guid GlobexId { get; private set; }

    public async ValueTask InitializeAsync()
    {
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory, OwnerEmail, "Acme");
        OwnerId = await Factory.UserIdAsync(OwnerEmail);
        AcmeId = await Factory.WorkspaceIdAsync("Acme");
        await Factory.CreateOwnerOfNewWorkspaceAsync(GilEmail, "Globex");
        GlobexId = await Factory.WorkspaceIdAsync("Globex");
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>
/// SEC-08 (ADR 0037): workspace API keys. Owners and admins make them on the workspace's keys page; each acts as its own
/// service account, a member of the workspace with the role chosen (Viewer or Editor), so its role, the access it is
/// given and the audit log work as for a person. Service accounts never sign in, are never emailed, and are not people:
/// not in the member list, not in teams, not changed from the members page. Revoking a key stops it; deleting it
/// removes its membership and access too. Keys of another workspace answer 404.
/// </summary>
public sealed class ApiKeyTests(ApiKeyFixture app) : IClassFixture<ApiKeyFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_admin_makes_a_key_shown_once_with_a_service_account_of_its_own()
    {
        var response = await app.Owner.PostKeyFormAsync("acme", "Docs sync", WorkspaceRole.Editor, ["guides:read", "guides:write"], days: 0);
        var key = await ApiTokenData.SecretInAsync(response);

        key.Should().StartWith("nabu_key_").And.HaveLength(52);
        var row = await app.Factory.TokenRowAsync(key);
        row.Kind.Should().Be(ApiTokenKind.WorkspaceKey);
        row.WorkspaceId.Should().Be(app.AcmeId);
        row.ExpiresUtc.Should().BeNull("it was made to never expire");
        row.CreatedByUserId.Should().Be(app.OwnerId);
        row.Scopes.Should().Be("guides:read guides:write");

        var account = await app.Factory.AccountAsync(row.UserId);
        account.IsServiceAccount.Should().BeTrue();
        account.DisplayName.Should().Be("Docs sync");
        account.UserName.Should().StartWith("nabu-api-key-").And.NotContain("@");
        account.Email.Should().BeNull();
        account.NormalizedEmail.Should().BeNull();
        account.EmailConfirmed.Should().BeFalse();
        account.PasswordHash.Should().BeNull();
        (await app.Factory.QueryAsync(db => db.UserLogins.CountAsync(l => l.UserId == row.UserId, Ct))).Should().Be(0);
        var membership = await app.Factory.MembershipAsync(app.AcmeId, row.UserId);
        membership!.Role.Should().Be(WorkspaceRole.Editor);
        membership.DeactivatedUtc.Should().BeNull();

        var page = await app.Owner.OpenAsync("/w/acme/apikeys");
        page.QuerySelector("#new-secret-value").Should().BeNull("a key is shown only once");
        page.DocumentElement.OuterHtml.Should().NotContain(key[13..]);
        page.QuerySelector($"#key-list tr[data-key-id='{row.Id}']")!.TextContent.Should().Contain("Docs sync").And.Contain("Editor").And.Contain("Never").And.Contain(key[..13]);

        var created = (await app.Factory.AuditAsync(row.Id)).Should().ContainSingle(e => e.Action == "api_key.created").Which;
        created.ActorUserId.Should().Be(app.OwnerId);
        created.Details.Should().Contain(new Dictionary<string, string>
        {
            ["role"] = "Editor",
            ["scopes"] = "guides:read guides:write",
            ["expires"] = "never",
            ["serviceAccountId"] = row.UserId.ToString(),
        });
        app.Factory.Logs.AllText.Should().NotContain(key[9..], "a key is never logged");
    }

    [Fact]
    public async Task A_key_acts_with_its_role_and_the_access_it_is_given()
    {
        var handbooks = await app.Factory.CreateFolderAsync(app.AcmeId, app.OwnerId, "Handbooks");
        var board = await app.Factory.CreateFolderAsync(app.AcmeId, app.OwnerId, "Board", restricted: true);
        var open = await app.Factory.CreateGuideAsync(ApiKeyFixture.OwnerEmail, "Holiday policy", handbooks.Id);
        var minutes = await app.Factory.CreateGuideAsync(ApiKeyFixture.OwnerEmail, "Board minutes", board.Id);
        var reader = await app.Owner.CreateKeyAsync("acme", "Board reader", WorkspaceRole.Viewer, ["guides:read", "guides:write"]);
        var readerId = (await app.Factory.TokenRowAsync(reader)).UserId;

        var me = await (await app.Factory.ApiGetAsync(reader, "/api/v1/me")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        me.GetProperty("id").GetGuid().Should().Be(readerId);
        me.GetProperty("displayName").GetString().Should().Be("Board reader");
        me.GetProperty("workspaces").EnumerateArray().Select(w => (w.GetProperty("name").GetString(), w.GetProperty("role").GetString())).Should().Equal([("Acme", "Viewer")]);
        (await app.Factory.ApiGetAsync(reader, $"/api/v1/guides/{open.Id}")).StatusCode.Should().Be(HttpStatusCode.OK, "a Viewer reads outside Restricted folders");
        (await app.Factory.ApiGetAsync(reader, $"/api/v1/guides/{minutes.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a Restricted folder stops the role default");
        (await app.Factory.ApiAsync(reader, HttpMethod.Post, "/api/v1/guides", new { title = "Viewers do not write" })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "its role caps it, whatever its scopes");

        // The share dialog offers the key, marked as one, and gives it access like a person.
        var candidates = await (await app.Owner.ApiGetAsync($"/api/v1/folders/{board.Id}/access/candidates?q=Board%20reader", app.AcmeId)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var candidate = candidates.EnumerateArray().Should().ContainSingle().Which;
        candidate.GetProperty("principalId").GetGuid().Should().Be(readerId);
        candidate.GetProperty("isApiKey").GetBoolean().Should().BeTrue();
        candidate.GetProperty("role").GetString().Should().Be("Viewer");
        var given = await app.Owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{board.Id}/access/users/{readerId}", new { level = "View" }, headers: new Dictionary<string, string> { ["X-Nabu-Workspace"] = app.AcmeId.ToString() });
        given.StatusCode.Should().Be(HttpStatusCode.OK, await given.Content.ReadAsStringAsync(Ct));
        (await given.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("isApiKey").GetBoolean().Should().BeTrue();
        var list = await (await app.Owner.ApiGetAsync($"/api/v1/guides/{minutes.Id}/access")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        list.GetProperty("inherited").EnumerateArray().Should().Contain(i => i.GetProperty("principalId").GetGuid() == readerId && i.GetProperty("isApiKey").GetBoolean());

        (await app.Factory.ApiGetAsync(reader, $"/api/v1/guides/{minutes.Id}")).StatusCode.Should().Be(HttpStatusCode.OK, "a grant on the Restricted folder lets it in");

        // An Editor key makes guides of its own, and what it does is its service account's doing.
        var writer = await app.Owner.CreateKeyAsync("acme", "Importer", WorkspaceRole.Editor, ["guides:read", "guides:write"]);
        var writerId = (await app.Factory.TokenRowAsync(writer)).UserId;
        var created = await app.Factory.ApiAsync(writer, HttpMethod.Post, "/api/v1/guides", new { title = "Imported guide", folderId = handbooks.Id });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var guideId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        (await app.Factory.GuideRowAsync(guideId)).OwnerId.Should().Be(writerId);
        (await app.Factory.ApiAsync(writer, HttpMethod.Delete, $"/api/v1/guides/{guideId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.AuditAsync(guideId)).Should().ContainSingle(e => e.Action == "guide.deleted").Which.ActorUserId.Should().Be(writerId);
    }

    [Fact]
    public async Task A_key_acts_in_its_own_workspace_only()
    {
        var key = await app.Owner.CreateKeyAsync("acme", "Acme reporter", WorkspaceRole.Editor, ["guides:read"]);
        var gilsGuide = await app.Factory.CreateGuideAsync(ApiKeyFixture.GilEmail, "Globex expenses");

        (await app.Factory.ApiGetAsync(key, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(key, "/api/v1/guides", app.GlobexId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiGetAsync(key, $"/api/v1/guides/{gilsGuide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Service_accounts_never_sign_in_and_have_no_address_to_email()
    {
        var key = await app.Owner.CreateKeyAsync("acme", "Mailer bot", WorkspaceRole.Viewer, ["guides:read"]);
        var accountId = (await app.Factory.TokenRowAsync(key)).UserId;
        var account = await app.Factory.AccountAsync(accountId);

        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<SignInManager<NabuUser>>().CanSignInAsync(account)).Should().BeFalse();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
            (await users.HasPasswordAsync(account)).Should().BeFalse();
            (await users.FindByEmailAsync(account.UserName!)).Should().BeNull();
        }

        // Asking for a password reset with its user name sends nothing, and says what it says for any address.
        var before = app.Factory.Outbox.Messages.Count;
        using var visitor = new TestBrowser(app.Factory);
        await visitor.OpenAsync("/Account/ForgotPassword");
        await visitor.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Email"] = account.UserName + "@example.com" });
        await app.Factory.RunJobsAsync();
        app.Factory.Outbox.Messages.Count.Should().Be(before);

        // No sign-in page accepts it: it has no email address or password, and the extension's sign-in needs a session.
        using var browser = new TestBrowser(app.Factory);
        var signIn = await browser.SignInAsync(account.UserName!, "anything");
        signIn.StatusCode.Should().Be(HttpStatusCode.OK, "the form is shown again");
        TestBrowser.Location(await browser.GetAsync("/w/acme")).Should().StartWith("/Account/Login");
    }

    [Fact]
    public async Task Service_accounts_are_not_members_or_team_people_and_the_members_page_cannot_change_them()
    {
        var key = await app.Owner.CreateKeyAsync("acme", "Hidden robot", WorkspaceRole.Editor, ["guides:read"]);
        var accountId = (await app.Factory.TokenRowAsync(key)).UserId;
        await app.Owner.OpenAsync("/w/acme/teams");
        await app.Owner.SubmitAsync("#team-create", new Dictionary<string, string?> { ["name"] = "Robots" });

        var members = await app.Owner.OpenAsync("/w/acme/members");
        members.QuerySelector("main")!.TextContent.Should().NotContain("Hidden robot");
        members.QuerySelectorAll("#deactivate-receiver option").Select(o => o.GetAttribute("value")).Should().NotContain(accountId.ToString());
        var teams = await app.Owner.OpenAsync("/w/acme/teams");
        teams.QuerySelectorAll("select[name='userId'] option").Select(o => o.GetAttribute("value")).Should().NotBeEmpty().And.NotContain(accountId.ToString());
        (await app.Owner.OpenAsync("/w/acme/apikeys")).QuerySelector("#key-list")!.TextContent.Should().Contain("Hidden robot", "keys are listed with the keys");

        // Hand-made posts to the members and teams pages are refused.
        await app.Owner.OpenAsync("/w/acme/members");
        await app.Owner.PostAsync("/w/acme/members?handler=ChangeRole", new Dictionary<string, string?> { ["userId"] = accountId.ToString(), ["role"] = "Owner" });
        (await app.Owner.MembersPageMessagesAsync()).Should().Contain("That person is not a member of this workspace.");
        await app.Owner.PostAsync("/w/acme/members?handler=Remove", new Dictionary<string, string?> { ["userId"] = accountId.ToString() });
        (await app.Owner.MembersPageMessagesAsync()).Should().Contain("That person is not a member of this workspace.");
        await app.Owner.PostAsync("/w/acme/members?handler=Deactivate", new Dictionary<string, string?> { ["userId"] = accountId.ToString(), ["receiverId"] = app.OwnerId.ToString() });
        (await app.Owner.MembersPageMessagesAsync()).Should().Contain("That person is not a member of this workspace.");
        var team = await app.Factory.QueryAsync(db => db.Teams.Where(t => t.WorkspaceId == app.AcmeId && t.Name == "Robots").Select(t => t.Id).SingleAsync(Ct));
        await app.Owner.OpenAsync("/w/acme/teams");
        await app.Owner.PostAsync($"/w/acme/teams?handler=AddMember&id={team}&userId={accountId}", new Dictionary<string, string?>());
        (await app.Owner.OpenAsync("/w/acme/teams")).QuerySelector(".alert-danger")!.TextContent.Should().Contain("That person is not a member of this workspace.");

        var membership = await app.Factory.MembershipAsync(app.AcmeId, accountId);
        membership!.Role.Should().Be(WorkspaceRole.Editor, "it is never an owner, nor changed from the members page");
        membership.DeactivatedUtc.Should().BeNull();
        (await app.Factory.QueryAsync(db => db.TeamMembers.AnyAsync(m => m.UserId == accountId, Ct))).Should().BeFalse();
        (await app.Factory.ApiGetAsync(key, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Revoking_a_key_stops_it_and_deleting_it_removes_its_membership_and_access()
    {
        var folder = await app.Factory.CreateFolderAsync(app.AcmeId, app.OwnerId, "Archive", restricted: true);
        var key = await app.Owner.CreateKeyAsync("acme", "Old exporter", WorkspaceRole.Viewer, ["guides:read"]);
        var row = await app.Factory.TokenRowAsync(key);
        await app.Factory.GrantAsync(app.AcmeId, ItemRef.Folder(folder.Id), row.UserId, AccessLevel.View, app.OwnerId);
        (await app.Factory.ApiGetAsync(key, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        await app.Owner.OpenAsync("/w/acme/apikeys");
        await app.Owner.SubmitAndFollowAsync($"form[action*='handler=Revoke'][action*='{row.Id}']");

        app.Owner.Messages().Should().Contain("The API key is revoked.");
        (await app.Factory.ApiGetAsync(key, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        app.Owner.Page!.QuerySelector($"tr[data-key-id='{row.Id}']")!.TextContent.Should().Contain("Revoked");
        (await app.Factory.MembershipAsync(app.AcmeId, row.UserId)).Should().NotBeNull("its membership and access stay until it is deleted");

        await app.Owner.SubmitAndFollowAsync($"form[action*='handler=Delete'][action*='{row.Id}']");

        app.Owner.Messages().Should().Contain("The API key is deleted");
        app.Owner.Page!.QuerySelector($"tr[data-key-id='{row.Id}']").Should().BeNull();
        (await app.Factory.QueryAsync(db => db.ApiTokens.AnyAsync(t => t.Id == row.Id, Ct))).Should().BeFalse();
        (await app.Factory.MembershipAsync(app.AcmeId, row.UserId)).Should().BeNull();
        (await app.Factory.GrantsOfAsync(app.AcmeId, row.UserId)).Should().BeEmpty();
        (await app.Factory.AccountAsync(row.UserId)).IsServiceAccount.Should().BeTrue("the service account stays, so what it made keeps an owner");
        (await app.Factory.ApiGetAsync(key, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.AuditAsync(row.Id)).Select(e => e.Action).Should().Equal("api_key.created", "api_key.revoked", "api_key.deleted");
    }

    [Fact]
    public async Task A_key_whose_service_account_is_no_longer_an_active_member_is_refused()
    {
        var key = await app.Owner.CreateKeyAsync("acme", "Orphan", WorkspaceRole.Viewer, ["guides:read"]);
        var accountId = (await app.Factory.TokenRowAsync(key)).UserId;

        await GuideData.ExecuteAsync(app.Factory, db => db.WorkspaceMembers.IncludingDeactivated()
            .Where(m => m.UserId == accountId)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.DeactivatedUtc, DateTime.UtcNow), Ct));

        (await app.Factory.ApiGetAsync(key, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Keys_survive_the_people_who_made_them_leaving()
    {
        var (adaId, ada) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ada@example.com", WorkspaceRole.Admin);
        using var _ = ada;
        var key = await ada.CreateKeyAsync("acme", "Ada's integration", WorkspaceRole.Viewer, ["guides:read"]);

        (await app.Owner.DeactivateAsync(adaId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await app.Factory.AccountAsync(adaId)).DeactivatedUtc.Should().NotBeNull();
        (await app.Factory.ApiGetAsync(key, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK, "a key belongs to the workspace, not to a person");
        (await app.Owner.OpenAsync("/w/acme/apikeys")).QuerySelector("#key-list")!.TextContent.Should().Contain("Ada's integration").And.Contain("by ada");
    }

    [Fact]
    public async Task Only_owners_and_admins_manage_keys_and_a_key_is_never_an_Owner_SEC_08()
    {
        var (_, editor) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ed@example.com", WorkspaceRole.Editor);
        using var _ = editor;
        TestBrowser.Location(await editor.GetAsync("/w/acme/apikeys")).Should().StartWith("/Account/AccessDenied");

        var page = await app.Owner.OpenAsync("/w/acme/apikeys");
        page.QuerySelectorAll("select[name='Input.Role'] option").Select(o => o.GetAttribute("value")).Should().Equal("Viewer", "Editor", "Admin");

        var response = await app.Owner.PostKeyFormAsync("acme", "Too powerful", WorkspaceRole.Owner, ["guides:read"]);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("An API key is a Viewer, an Editor or an Admin of the workspace.").And.NotContain("new-secret-value");
        (await app.Factory.QueryAsync(db => db.Users.AnyAsync(u => u.DisplayName == "Too powerful", Ct))).Should().BeFalse();
    }

    [Fact]
    public async Task An_admin_key_reaches_the_members_and_the_audit_log_with_the_admin_scopes_SEC_08()
    {
        var (_, ada) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ada.keys@example.com", WorkspaceRole.Admin);
        using var _ = ada;
        var key = await ada.CreateKeyAsync("acme", "Security monitor", WorkspaceRole.Admin, ["audit:read", "workspace:admin"]);
        var row = await app.Factory.TokenRowAsync(key);
        (await app.Factory.MembershipAsync(app.AcmeId, row.UserId))!.Role.Should().Be(WorkspaceRole.Admin);
        (await app.Owner.OpenAsync("/w/acme/apikeys")).QuerySelector($"#key-list tr[data-key-id='{row.Id}']")!.TextContent.Should().Contain("Admin");

        (await app.Factory.ApiGetAsync(key, "/api/v1/workspace/members")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(key, "/api/v1/workspace/teams")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(key, "/api/v1/audit")).StatusCode.Should().Be(HttpStatusCode.OK);

        // The scopes still decide: an Admin key without them, or an Editor key with them, is refused.
        var reader = await app.Owner.CreateKeyAsync("acme", "Admin reader", WorkspaceRole.Admin, ["guides:read"]);
        (await app.Factory.ApiGetAsync(reader, "/api/v1/workspace/members")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiGetAsync(reader, "/api/v1/audit")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var editorKey = await app.Owner.CreateKeyAsync("acme", "Editor monitor", WorkspaceRole.Editor, ["audit:read", "workspace:admin"]);
        (await app.Factory.ApiGetAsync(editorKey, "/api/v1/workspace/members")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiGetAsync(editorKey, "/api/v1/audit")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // An Admin key cannot make Owners: only an Owner does.
        var (edId, ed) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ed.keys@example.com", WorkspaceRole.Editor);
        ed.Dispose();
        (await app.Factory.ApiAsync(key, HttpMethod.Put, $"/api/v1/workspace/members/{edId}/role", new { role = "Owner" })).StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await app.Factory.MembershipAsync(app.AcmeId, edId))!.Role.Should().NotBe(WorkspaceRole.Owner);
    }

    [Fact]
    public async Task A_key_is_revoked_or_deleted_only_on_its_own_workspaces_keys_page()
    {
        var key = await app.Owner.CreateKeyAsync("acme", "Acme only", WorkspaceRole.Viewer, ["guides:read"]);
        var keyId = (await app.Factory.TokenRowAsync(key)).Id;
        var token = await app.Owner.CreateTokenAsync("Olive's token", ["guides:read"]);
        var tokenId = (await app.Factory.TokenRowAsync(token)).Id;
        using var gil = new TestBrowser(app.Factory);
        (await gil.SignInAsync(ApiKeyFixture.GilEmail)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        await gil.OpenAsync("/w/globex/apikeys");
        foreach (var handler in new[] { "Revoke", "Delete" })
        {
            (await gil.PostAsync($"/w/globex/apikeys?handler={handler}&id={keyId}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await gil.PostAsync($"/w/globex/apikeys?handler={handler}&id={tokenId}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await app.Owner.OpenAsync("/w/acme/apikeys");
        (await app.Owner.PostAsync($"/w/acme/apikeys?handler=Delete&id={tokenId}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound, "a personal token is not a key");
        await app.Owner.OpenAsync("/Account/Tokens");
        (await app.Owner.PostAsync($"/Account/Tokens?handler=Revoke&id={keyId}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound, "a key is not a personal token, even for the owner who made it");
        (await gil.OpenAsync("/w/globex/apikeys")).DocumentElement.OuterHtml.Should().NotContain("Acme only");
        (await app.Factory.ApiGetAsync(key, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(token, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
