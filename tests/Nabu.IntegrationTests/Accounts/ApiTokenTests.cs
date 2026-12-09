using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Workspaces;
using Nabu.Web.Endpoints;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// Class fixture for SEC-08: the owner of "Acme" signed in, who is also an Editor of "Globex" (whose owner is Gil), and
/// the browser extension allowed.
/// </summary>
public sealed class ApiTokenFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string OwnerEmail = "owner@example.com";
    public const string GilEmail = "gil@globex.example";

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public TestBrowser Owner { get; private set; } = null!;

    public Guid OwnerId { get; private set; }

    public Guid GilId { get; private set; }

    public Guid AcmeId { get; private set; }

    public Guid GlobexId { get; private set; }

    public async ValueTask InitializeAsync()
    {
        Factory.AllowExtension();
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory, OwnerEmail, "Acme");
        OwnerId = await Factory.UserIdAsync(OwnerEmail);
        AcmeId = await Factory.WorkspaceIdAsync("Acme");
        GilId = await Factory.CreateOwnerOfNewWorkspaceAsync(GilEmail, "Globex");
        GlobexId = await Factory.WorkspaceIdAsync("Globex");
        await Factory.JoinAsync(GlobexId, OwnerId, WorkspaceRole.Editor);
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>
/// SEC-08 (ADR 0037): personal access tokens. A person makes a token on their tokens page with a name, scopes, a
/// lifetime and optionally one workspace; it is shown once and only its hash is stored. It acts as the person, within
/// its scopes and its workspace, on the API only; it is refused when unknown, revoked, expired, or when its person is
/// deactivated or leaves its workspace; and nobody can revoke someone else's. A person has at most 20 working tokens.
/// </summary>
public sealed class ApiTokenTests(ApiTokenFixture app) : IClassFixture<ApiTokenFixture>
{
    private static readonly string[] AllScopes = ["guides:read", "guides:write", "sharing", "recordings:write"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_token_is_shown_once_and_only_its_hash_is_stored()
    {
        var (userId, browser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "tara@example.com", WorkspaceRole.Editor);
        using var _ = browser;

        var token = await browser.CreateTokenAsync("Nightly export", ["sharing", "guides:read"], days: 30);

        token.Should().StartWith("nabu_pat_").And.HaveLength(52);
        var row = await app.Factory.TokenRowAsync(token);
        row.Kind.Should().Be(ApiTokenKind.Personal);
        row.UserId.Should().Be(userId);
        row.Name.Should().Be("Nightly export");
        row.Prefix.Should().Be(token[..13]);
        row.Scopes.Should().Be("guides:read sharing");
        row.WorkspaceId.Should().BeNull();
        row.ExpiresUtc.Should().BeCloseTo(DateTime.UtcNow.AddDays(30), TimeSpan.FromMinutes(1));
        row.LastUsedUtc.Should().BeNull();
        row.TokenHash.Should().Equal(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)));

        var page = await browser.OpenAsync("/Account/Tokens");
        page.QuerySelector("#new-secret-value").Should().BeNull("a token is shown only once");
        page.DocumentElement.OuterHtml.Should().NotContain(token[13..]).And.Contain(token[..13]);
        var listed = page.QuerySelector($"#token-list tr[data-token-id='{row.Id}']")!.TextContent;
        listed.Should().Contain("Nightly export").And.Contain("guides:read").And.Contain("sharing").And.Contain("All your workspaces").And.Contain("Never");

        var entry = (await app.Factory.AuditAsync(row.Id)).Should().ContainSingle(e => e.Action == "token.created").Which;
        entry.ActorUserId.Should().Be(userId);
        entry.Details.Should().Contain(new Dictionary<string, string> { ["scopes"] = "guides:read sharing" }).And.ContainKey("expires");
        var secret = token[9..];
        entry.Details.Values.Should().NotContain(v => v.Contains(secret, StringComparison.Ordinal));
        app.Factory.Logs.AllText.Should().NotContain(secret, "a token is never logged");
    }

    [Fact]
    public async Task A_token_acts_as_its_person_within_its_scopes_and_needs_no_antiforgery_token()
    {
        var (userId, browser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "rhea@example.com", WorkspaceRole.Editor);
        using var _ = browser;
        var reader = await browser.CreateTokenAsync("Reader", ["guides:read"]);
        var writer = await browser.CreateTokenAsync("Writer", ["guides:read", "guides:write"]);

        var me = await app.Factory.ApiGetAsync(reader, "/api/v1/me");
        me.StatusCode.Should().Be(HttpStatusCode.OK);
        (await me.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid().Should().Be(userId);
        (await app.Factory.ApiGetAsync(reader, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK);

        var refused = await app.Factory.ApiAsync(reader, HttpMethod.Post, "/api/v1/guides", new { title = "Not allowed" });
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refused.Headers.WwwAuthenticate.ToString().Should().Contain("insufficient_scope").And.Contain("guides:write");
        (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString().Should().Contain("guides:write");

        var created = await app.Factory.ApiAsync(writer, HttpMethod.Post, "/api/v1/guides", new { title = "Made with a token" });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var guideId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        (await app.Factory.GuideRowAsync(guideId)).OwnerId.Should().Be(userId);

        // Sharing and recording need their own scopes, whatever else the token has.
        (await app.Factory.ApiAsync(writer, HttpMethod.Put, $"/api/v1/guides/{guideId}/link", new { access = "Workspace" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiAsync(writer, HttpMethod.Get, $"/api/v1/guides/{guideId}/access")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiAsync(writer, HttpMethod.Post, "/api/v1/recordings", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiAsync(reader, HttpMethod.Post, "/api/v1/bulk-actions", new { action = "Delete", guideIds = new[] { guideId } })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiAsync(writer, HttpMethod.Post, "/api/v1/bulk-actions", new { action = "Share", guideIds = new[] { guideId }, userId = app.OwnerId, permission = "View" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiAsync(writer, HttpMethod.Post, "/api/v1/bulk-actions", new { action = "GiveAccess", guideIds = new[] { guideId }, userId = app.OwnerId, level = "View" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiAsync(writer, HttpMethod.Get, "/api/v1/access-candidates")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // What a token does is the person's doing, in the audit log as anywhere else.
        (await app.Factory.ApiAsync(writer, HttpMethod.Delete, $"/api/v1/guides/{guideId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.AuditAsync(guideId)).Should().ContainSingle(e => e.Action == "guide.deleted").Which.ActorUserId.Should().Be(userId);
    }

    [Fact]
    public async Task Making_a_folder_Restricted_with_a_token_also_needs_the_sharing_scope()
    {
        var writer = await app.Owner.CreateTokenAsync("Folders", ["guides:read", "guides:write"]);
        var sharer = await app.Owner.CreateTokenAsync("Folders and sharing", ["guides:write", "sharing"]);
        var folder = await app.Factory.CreateFolderAsync(app.AcmeId, app.OwnerId, "Handbooks");

        (await app.Factory.ApiAsync(writer, HttpMethod.Patch, $"/api/v1/folders/{folder.Id}", new { name = "Staff handbooks" }, app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.ApiAsync(writer, HttpMethod.Patch, $"/api/v1/folders/{folder.Id}", new { restricted = true }, app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.FolderAsync(folder.Id)).IsRestricted.Should().BeFalse();
        (await app.Factory.ApiAsync(sharer, HttpMethod.Patch, $"/api/v1/folders/{folder.Id}", new { restricted = true }, app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.FolderAsync(folder.Id)).IsRestricted.Should().BeTrue();
    }

    [Fact]
    public async Task Unknown_malformed_revoked_and_expired_tokens_are_refused()
    {
        var (_, browser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ugo@example.com", WorkspaceRole.Viewer);
        using var _ = browser;
        var revoked = await browser.CreateTokenAsync("To revoke", ["guides:read"]);
        var expired = await browser.CreateTokenAsync("To expire", ["guides:read"]);
        var working = await browser.CreateTokenAsync("Still working", ["guides:read"]);
        var revokedId = (await app.Factory.TokenRowAsync(revoked)).Id;
        var expiredId = (await app.Factory.TokenRowAsync(expired)).Id;
        (await app.Factory.ApiGetAsync(revoked, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        await browser.OpenAsync("/Account/Tokens");
        await browser.SubmitAndFollowAsync($"form[action*='handler=Revoke'][action*='{revokedId}']");
        browser.Messages().Should().Contain("The token is revoked.");
        await GuideData.ExecuteAsync(app.Factory, db => db.ApiTokens.Where(t => t.Id == expiredId)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.ExpiresUtc, DateTime.UtcNow.AddMinutes(-1)), Ct));

        var unknown = ApiTokenSecret.Create(ApiTokenKind.Personal).Token;
        foreach (var token in new[] { unknown, "nabu_pat_short", revoked, expired, working[..^1] + (working[^1] == 'A' ? 'B' : 'A') })
        {
            var response = await app.Factory.ApiGetAsync(token, "/api/v1/me");
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, token[..13]);
            response.Headers.WwwAuthenticate.ToString().Should().Contain("invalid_token");
        }

        (await app.Factory.ApiGetAsync(working, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await browser.OpenAsync("/Account/Tokens");
        page.QuerySelector($"tr[data-token-id='{revokedId}']")!.TextContent.Should().Contain("Revoked");
        page.QuerySelector($"tr[data-token-id='{expiredId}']")!.TextContent.Should().Contain("Expired");
        (await app.Factory.AuditAsync(revokedId)).Should().ContainSingle(e => e.Action == "token.revoked");
    }

    [Fact]
    public async Task Tokens_never_open_pages_hubs_or_images()
    {
        var token = await app.Owner.CreateTokenAsync("Everything", AllScopes);
        var guide = await app.Factory.CreateGuideAsync(ApiTokenFixture.OwnerEmail, "Pages are for people");
        (await app.Factory.ApiGetAsync(token, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        foreach (var page in new[] { "/w/acme", "/Account/Tokens", "/Account/Sessions", $"/guides/{guide.Id}", $"/guides/{guide.Id}/edit", $"/guides/{guide.Id}/steps/{guide.ImageStepId}/image", "/w/acme/members" })
        {
            var response = await app.Factory.ApiGetAsync(token, page);
            TestBrowser.IsRedirect(response.StatusCode).Should().BeTrue(page);
            TestBrowser.Location(response).Should().StartWith("/Account/Login", page);
        }

        (await app.Factory.ApiAsync(token, HttpMethod.Post, "/hubs/exports/negotiate?negotiateVersion=1")).StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_token_reads_step_images_through_the_api_not_through_the_pages_signed_addresses()
    {
        var token = await app.Owner.CreateTokenAsync("Images", ["guides:read"]);
        var guide = await app.Factory.CreateGuideAsync(ApiTokenFixture.OwnerEmail, "With a picture");

        var image = await app.Factory.ApiGetAsync(token, $"/api/v1/guides/{guide.Id}/steps/{guide.ImageStepId}/image?w=400");
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        image.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        image.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await image.Content.ReadAsByteArrayAsync(Ct)).Should().NotBeEmpty();
        (await app.Factory.ApiGetAsync(token, $"/api/v1/guides/{guide.Id}/steps/{guide.TextStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a text step has no image");

        // The image addresses in a guide are signed for the person's browser, which a token does not open.
        var read = await (await app.Factory.ApiGetAsync(token, $"/api/v1/guides/{guide.Id}")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var signed = read.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("image")).First(i => i.ValueKind == JsonValueKind.Object).GetProperty("url").GetString()!;
        (await app.Factory.ApiGetAsync(token, signed)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Owner.GetAsync(signed)).StatusCode.Should().Be(HttpStatusCode.OK, "the same address opens in the person's browser");
    }

    [Fact]
    public async Task A_token_limited_to_one_workspace_cannot_reach_the_persons_others()
    {
        var gilsGuide = await app.Factory.CreateGuideAsync(ApiTokenFixture.GilEmail, "Globex travel policy");
        await app.Factory.ShareAsync(gilsGuide.Id, ApiTokenFixture.OwnerEmail, SharePermission.View);
        var acmeOnly = await app.Owner.CreateTokenAsync("Acme only", ["guides:read"], workspaceId: app.AcmeId);
        var everywhere = await app.Owner.CreateTokenAsync("Everywhere", ["guides:read"]);
        (await app.Factory.TokenRowAsync(acmeOnly)).WorkspaceId.Should().Be(app.AcmeId);
        (await app.Owner.OpenAsync("/Account/Tokens")).QuerySelector($"tr[data-token-id='{(await app.Factory.TokenRowAsync(acmeOnly)).Id}']")!.TextContent.Should().Contain("Acme");

        var me = await (await app.Factory.ApiGetAsync(acmeOnly, "/api/v1/me")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        me.GetProperty("workspaces").EnumerateArray().Select(w => w.GetProperty("name").GetString()).Should().Equal("Acme");
        (await app.Factory.ApiGetAsync(acmeOnly, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(acmeOnly, "/api/v1/guides", app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(acmeOnly, "/api/v1/guides", app.GlobexId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiGetAsync(acmeOnly, "/api/v1/folders", app.GlobexId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiGetAsync(acmeOnly, $"/api/v1/guides/{gilsGuide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a guide resolves its own workspace, which the token cannot reach");

        (await app.Factory.ApiGetAsync(everywhere, "/api/v1/guides", app.GlobexId)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(everywhere, $"/api/v1/guides/{gilsGuide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Deactivation_stops_the_tokens_of_the_workspace_and_then_all_of_them()
    {
        var (dinaId, dina) = await app.Factory.SignedInMemberAsync(app.AcmeId, "dina@example.com", WorkspaceRole.Editor);
        using var _ = dina;
        await app.Factory.JoinAsync(app.GlobexId, dinaId, WorkspaceRole.Editor);
        var acmeOnly = await dina.CreateTokenAsync("Acme only", ["guides:read"], workspaceId: app.AcmeId);
        var everywhere = await dina.CreateTokenAsync("Everywhere", ["guides:read"]);

        (await app.Owner.DeactivateAsync(dinaId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await app.Factory.ApiGetAsync(acmeOnly, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.TokenRowAsync(acmeOnly)).RevokedUtc.Should().NotBeNull("it never works again, even after a reactivation");
        (await app.Factory.ApiGetAsync(everywhere, "/api/v1/guides", app.GlobexId)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(everywhere, "/api/v1/guides", app.AcmeId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.AuditAsync(dinaId)).Single(e => e.Action == "member.deactivated").Details["tokensRevoked"].Should().Be("1");

        using var gil = new TestBrowser(app.Factory);
        (await gil.SignInAsync(ApiTokenFixture.GilEmail)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await gil.DeactivateAsync(dinaId, app.GilId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await app.Factory.AccountAsync(dinaId)).DeactivatedUtc.Should().NotBeNull("Globex was her last workspace");
        (await app.Factory.ApiGetAsync(everywhere, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.TokenRowAsync(everywhere)).RevokedUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task A_token_of_a_deactivated_account_is_refused_even_if_it_was_not_revoked()
    {
        var (userId, browser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "zed@example.com", WorkspaceRole.Viewer);
        using var _ = browser;
        var token = await browser.CreateTokenAsync("Unrevoked", ["guides:read"]);

        await GuideData.ExecuteAsync(app.Factory, db => db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(set => set.SetProperty(u => u.DeactivatedUtc, DateTime.UtcNow), Ct));

        (await app.Factory.ApiGetAsync(token, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Leaving_a_workspace_stops_the_tokens_limited_to_it()
    {
        var (remyId, remy) = await app.Factory.SignedInMemberAsync(app.AcmeId, "remy@example.com", WorkspaceRole.Viewer);
        using var _ = remy;
        var token = await remy.CreateTokenAsync("Acme only", ["guides:read"], workspaceId: app.AcmeId);
        (await app.Factory.ApiGetAsync(token, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK);

        await app.Owner.OpenAsync("/Workspace/Members");
        (await app.Owner.SubmitAsync(app.Owner.FormNear("form[action*='handler=Remove']", "remy@example.com"))).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await app.Factory.ApiGetAsync(token, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await app.Factory.TokenRowAsync(token)).RevokedUtc.Should().NotBeNull("rejoining later does not bring it back");
        (await app.Factory.MembershipAsync(app.AcmeId, remyId)).Should().BeNull();
    }

    [Fact]
    public async Task A_person_has_at_most_twenty_working_tokens()
    {
        var (userId, browser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "max@example.com", WorkspaceRole.Viewer);
        using var _ = browser;
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var tokens = scope.ServiceProvider.GetRequiredService<ApiTokenService>();
            for (var i = 0; i < ApiTokenService.MaxActivePersonalTokens; i++)
            {
                (await tokens.CreatePersonalAsync(userId, $"Token {i}", ["guides:read"], 30, null, Ct)).Succeeded.Should().BeTrue();
            }
        }

        var refused = await browser.PostTokenFormAsync("One too many", ["guides:read"]);
        refused.StatusCode.Should().Be(HttpStatusCode.OK);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("You already have 20 working tokens").And.NotContain("new-secret-value");

        var first = await app.Factory.QueryAsync(db => db.ApiTokens.Where(t => t.UserId == userId).OrderBy(t => t.CreatedUtc).Select(t => t.Id).FirstAsync(Ct));
        await browser.OpenAsync("/Account/Tokens");
        await browser.SubmitAndFollowAsync($"form[action*='handler=Revoke'][action*='{first}']");
        (await browser.CreateTokenAsync("Now there is room", ["guides:read"])).Should().StartWith("nabu_pat_");
    }

    [Fact]
    public async Task Nobody_can_see_or_revoke_someone_elses_token()
    {
        var (_, victim) = await app.Factory.SignedInMemberAsync(app.AcmeId, "vera@example.com", WorkspaceRole.Editor);
        using var _ = victim;
        var (_, mallory) = await app.Factory.SignedInMemberAsync(app.AcmeId, "mort@example.com", WorkspaceRole.Editor);
        using var __ = mallory;
        var token = await victim.CreateTokenAsync("Vera's", ["guides:read"]);
        var tokenId = (await app.Factory.TokenRowAsync(token)).Id;

        await mallory.OpenAsync("/Account/Tokens");
        (await mallory.PostAsync($"/Account/Tokens?handler=Revoke&id={tokenId}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await mallory.PostAsync($"/Account/Tokens?handler=Revoke&id={Guid.NewGuid()}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await app.Owner.OpenAsync("/Account/Tokens");
        (await app.Owner.PostAsync($"/Account/Tokens?handler=Revoke&id={tokenId}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound, "not even the workspace's owner can");

        (await app.Factory.ApiGetAsync(token, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.TokenRowAsync(token)).RevokedUtc.Should().BeNull();
        (await mallory.OpenAsync("/Account/Tokens")).DocumentElement.OuterHtml.Should().NotContain(token[..13], "people see only their own tokens");
    }

    [Fact]
    public async Task Scopes_do_not_limit_the_sign_in_cookie_or_the_browser_extension()
    {
        var cookie = await app.Owner.SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new { title = "With the cookie" });
        cookie.StatusCode.Should().Be(HttpStatusCode.Created);

        var extension = await app.Factory.AccessTokenAsync(app.Owner);
        using var client = app.Factory.BearerClient(extension);
        var made = await client.PostAsJsonAsync("/api/v1/guides", new { title = "With the extension" }, Ct);
        made.StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.GetAsync(new Uri("/api/v1/folders", UriKind.Relative), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Every_API_endpoint_declares_the_scope_a_token_needs()
    {
        var endpoints = app.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.TrimStart('/').StartsWith("api/", StringComparison.OrdinalIgnoreCase) == true)
            .ToList();

        endpoints.Should().HaveCountGreaterThan(40);
        endpoints.Where(e => e.Metadata.GetMetadata<ApiScopeMetadata>() is null)
            .Select(e => e.RoutePattern.RawText + " " + string.Join(",", e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? []))
            .Should().BeEmpty("every /api endpoint must say which scope a personal access token or API key needs (RequireApiScope or AllowAnyApiScope)");
        endpoints.Select(e => e.Metadata.GetMetadata<ApiScopeMetadata>()!.Scope).Where(s => s is not null)
            .Should().OnlyContain(s => ApiScopes.IsKnown(s));
        // COL-06 (ADR 0041): a person's own notifications need no scope either.
        endpoints.Where(e => e.Metadata.GetMetadata<ApiScopeMetadata>()!.Scope is null).Select(e => e.RoutePattern.RawText!)
            .Where(r => !r.StartsWith("/api/v1/notifications", StringComparison.Ordinal))
            .Should().BeEquivalentTo(["/api/v1/server-info", "/api/v1/me"], "only these need no scope");
    }
}

/// <summary>SEC-08 (ADR 0037): when a token was last used is written once a minute at most, with a fake clock.</summary>
public sealed class ApiTokenLastUsedTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Last_used_is_written_at_most_once_a_minute()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(clock));
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var token = await owner.CreateTokenAsync("Clock", ["guides:read"]);
        var start = clock.GetUtcNow().UtcDateTime;

        (await factory.ApiGetAsync(token, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await factory.TokenRowAsync(token)).LastUsedUtc.Should().BeCloseTo(start, TimeSpan.FromSeconds(1));

        clock.Advance(TimeSpan.FromSeconds(40));
        (await factory.ApiGetAsync(token, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await factory.TokenRowAsync(token)).LastUsedUtc.Should().BeCloseTo(start, TimeSpan.FromSeconds(1), "not on every request");

        clock.Advance(TimeSpan.FromSeconds(30));
        (await factory.ApiGetAsync(token, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await factory.TokenRowAsync(token)).LastUsedUtc.Should().BeCloseTo(start.AddSeconds(70), TimeSpan.FromSeconds(1));
    }
}
