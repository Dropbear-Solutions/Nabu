using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Accounts;
using static Nabu.IntegrationTests.Infrastructure.FakeMicrosoft;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// Class fixture: Microsoft sign-in configured (fake handler), a local owner of "Acme", the workspace linked to the
/// Contoso tenant, and people joining automatically as Editor.
/// </summary>
public sealed class MicrosoftFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public FakeMicrosoftAccounts Microsoft { get; private set; } = null!;

    public TestBrowser Owner { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Microsoft = Factory.UseMicrosoft();
        Factory.Settings["Authentication:Microsoft:DefaultRole"] = "Editor";
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory);
        await MicrosoftData.BindTenantAsync(Factory, "Acme", Contoso);
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>SEC-16: who a Microsoft sign-in becomes, and who it never becomes.</summary>
public sealed class MicrosoftSignInTests(MicrosoftFixture app) : IClassFixture<MicrosoftFixture>
{
    [Fact]
    public async Task People_from_the_linked_organisation_join_automatically_with_the_default_role()
    {
        using var browser = new TestBrowser(app.Factory);
        var carl = FakeMicrosoftUser.In(Contoso, "carl@contoso.com", "Carl Contoso");

        await browser.SignInWithMicrosoftAsync(app.Microsoft, carl);

        browser.PageUrl.Should().Be("/w/acme");
        var me = await browser.MeAsync();
        me!.Email.Should().Be("carl@contoso.com");
        me.DisplayName.Should().Be("Carl Contoso");
        me.Workspaces.Should().ContainSingle().Which.Should().Be(new MeWorkspace(me.Workspaces[0].Id, "Acme", "Editor"));

        var user = await MicrosoftData.FindUserAsync(app.Factory, "carl@contoso.com");
        user.Logins.Should().ContainSingle().Which.Should().Be(("Microsoft", carl.ProviderKey));
        user.HasPassword.Should().BeFalse();
    }

    [Fact]
    public async Task Signing_in_again_asks_microsoft_to_check_again_and_counts_from_when_microsoft_last_checked()
    {
        // NFR-09 (ADR 0073, ASVS 6.8.4 and 7.5): Microsoft's auth_time, when it sends one, is when the sign-in began.
        using var browser = new TestBrowser(app.Factory);
        var erin = FakeMicrosoftUser.In(Contoso, "erin@contoso.com", "Erin Contoso");
        await browser.SignInWithMicrosoftAsync(app.Microsoft, erin with { AuthTime = DateTimeOffset.UtcNow.AddHours(-2) });
        app.Microsoft.LastPrompt.Should().BeNull("an ordinary sign-in may use Microsoft's own session");

        await browser.OpenAsync("/Account/Tokens");
        var login = TestBrowser.Location(await browser.SubmitAsync("#create-token", new Dictionary<string, string?> { ["Input.Name"] = "CI" }));
        login.Should().StartWith("/Account/Login?", "Microsoft last checked who this is two hours ago");

        await browser.SignInWithMicrosoftAsync(app.Microsoft, erin with { AuthTime = DateTimeOffset.UtcNow }, login);
        app.Microsoft.LastPrompt.Should().Be("login");
        browser.PageUrl.Should().Be("/Account/Tokens");
        await browser.SubmitAndFollowAsync("#create-token", new Dictionary<string, string?> { ["Input.Name"] = "CI" });
        browser.Page!.QuerySelector("#new-secret-value").Should().NotBeNull("the token was made");
    }

    [Fact]
    public async Task A_microsoft_session_older_than_nabus_limit_still_starts_a_new_nabu_sign_in()
    {
        // Microsoft's auth_time decides only whether the sign-in is recent, never how long Nabu's session lasts.
        using var browser = new TestBrowser(app.Factory);
        await browser.SignInWithMicrosoftAsync(app.Microsoft, FakeMicrosoftUser.In(Contoso, "fred@contoso.com") with { AuthTime = DateTimeOffset.UtcNow.AddDays(-45) });

        (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await browser.MeAsync())!.Email.Should().Be("fred@contoso.com");
    }

    [Fact]
    public async Task A_second_sign_in_finds_the_account_by_tenant_and_object_id_even_if_the_email_changed()
    {
        var dora = FakeMicrosoftUser.In(Contoso, "dora@contoso.com");
        using (var first = new TestBrowser(app.Factory))
        {
            await first.SignInWithMicrosoftAsync(app.Microsoft, dora);
        }

        using var browser = new TestBrowser(app.Factory);
        await browser.SignInWithMicrosoftAsync(app.Microsoft, dora with { Email = "dora.renamed@contoso.com" });

        (await browser.MeAsync())!.Email.Should().Be("dora@contoso.com");
    }

    [Fact]
    public async Task A_pending_invitation_lets_someone_from_another_organisation_join()
    {
        await app.Owner.InviteAsync(app.Factory, "ivy@fabrikam.com", WorkspaceRole.Viewer);
        using var browser = new TestBrowser(app.Factory);

        await browser.SignInWithMicrosoftAsync(app.Microsoft, FakeMicrosoftUser.In(Fabrikam, "Ivy@Fabrikam.com"));

        var me = await browser.MeAsync();
        me!.Workspaces.Should().ContainSingle().Which.Role.Should().Be("Viewer");
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var invitation = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Invitations
            .SingleAsync(i => i.Email == "ivy@fabrikam.com", TestContext.Current.CancellationToken);
        invitation.AcceptedUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Without_an_invitation_people_from_other_organisations_are_asked_to_get_one()
    {
        using var browser = new TestBrowser(app.Factory);

        await browser.SignInWithMicrosoftAsync(app.Microsoft, FakeMicrosoftUser.In(Fabrikam, "stranger@fabrikam.com"));

        browser.PageUrl.Should().StartWith("/Account/ExternalLogin");
        browser.Page!.QuerySelector("#microsoft-sign-in-message")!.TextContent.Should().Contain("ask your administrator for an invitation");
        (await browser.MeAsync()).Should().BeNull();
        (await MicrosoftData.UserExistsAsync(app.Factory, "stranger@fabrikam.com")).Should().BeFalse();
    }

    [Fact]
    public async Task A_Microsoft_sign_in_never_takes_over_a_local_account_with_the_same_email()
    {
        // The attacker controls a Microsoft account in the linked tenant whose email claims to be the owner's.
        using var browser = new TestBrowser(app.Factory);

        await browser.SignInWithMicrosoftAsync(app.Microsoft, FakeMicrosoftUser.In(Contoso, "OWNER@example.com"));

        (await browser.MeAsync()).Should().BeNull();
        browser.Page!.QuerySelector("#microsoft-sign-in-message")!.TextContent.Should().Contain("sign in with your email address and password, then link Microsoft");
        (await MicrosoftData.FindUserAsync(app.Factory, "owner@example.com")).Logins.Should().BeEmpty();
    }

    [Fact]
    public async Task Linking_needs_the_local_account_signed_in_and_then_Microsoft_signs_in_to_it()
    {
        using var lena = await app.Owner.AddMemberAsync(app.Factory, "lena@example.com", WorkspaceRole.Editor, "Lena");
        var microsoft = FakeMicrosoftUser.In(Fabrikam, "lena@fabrikam.com");

        await lena.LinkMicrosoftAsync(app.Microsoft, microsoft);

        lena.Messages().Should().Contain("Your Microsoft account is linked");
        lena.Page!.QuerySelector("form[action*='handler=UnlinkMicrosoft']").Should().NotBeNull();
        using var elsewhere = new TestBrowser(app.Factory);
        await elsewhere.SignInWithMicrosoftAsync(app.Microsoft, microsoft);
        (await elsewhere.MeAsync())!.Email.Should().Be("lena@example.com");

        // Lena has a password, so she can unlink; Microsoft then no longer signs in to her account.
        await lena.OpenAsync("/Account/Profile");
        await lena.SubmitAndFollowAsync("form[action*='handler=UnlinkMicrosoft']");
        lena.Messages().Should().Contain("Your Microsoft account is unlinked");
        (await MicrosoftData.FindUserAsync(app.Factory, "lena@example.com")).Logins.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Microsoft_account_can_only_be_linked_to_one_Nabu_account()
    {
        using var max = await app.Owner.AddMemberAsync(app.Factory, "max@example.com", WorkspaceRole.Viewer, "Max");
        using var mia = await app.Owner.AddMemberAsync(app.Factory, "mia@example.com", WorkspaceRole.Viewer, "Mia");
        var shared = FakeMicrosoftUser.In(Fabrikam, "shared@fabrikam.com");
        await max.LinkMicrosoftAsync(app.Microsoft, shared);

        await mia.LinkMicrosoftAsync(app.Microsoft, shared);

        mia.Messages().Should().Contain("already linked to another Nabu account");
        (await MicrosoftData.FindUserAsync(app.Factory, "mia@example.com")).Logins.Should().BeEmpty();
    }

    [Fact]
    public async Task Unlinking_is_blocked_while_Microsoft_is_the_only_way_to_sign_in()
    {
        using var browser = new TestBrowser(app.Factory);
        var nina = FakeMicrosoftUser.In(Contoso, "nina@contoso.com");
        await browser.SignInWithMicrosoftAsync(app.Microsoft, nina);

        await browser.OpenAsync("/Account/Profile");
        await browser.SubmitAndFollowAsync("form[action*='handler=UnlinkMicrosoft']");
        browser.Messages().Should().Contain("Set a password before you unlink Microsoft");
        (await MicrosoftData.FindUserAsync(app.Factory, "nina@contoso.com")).Logins.Should().ContainSingle();

        await browser.OpenAsync("/Account/ChangePassword");
        await browser.SubmitAndFollowAsync("#set-password-form", new Dictionary<string, string?>
        {
            ["SetInput.NewPassword"] = AccountScenarios.Password,
            ["SetInput.ConfirmPassword"] = AccountScenarios.Password,
        });
        await browser.OpenAsync("/Account/Profile");
        await browser.SubmitAndFollowAsync("form[action*='handler=UnlinkMicrosoft']");
        browser.Messages().Should().Contain("Your Microsoft account is unlinked");

        // Nina's email now belongs to a local account, which Microsoft sign-in never takes over.
        using var again = new TestBrowser(app.Factory);
        await again.SignInWithMicrosoftAsync(app.Microsoft, nina);
        (await again.MeAsync()).Should().BeNull();
        (await again.SignInAsync("nina@contoso.com")).StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task An_owner_links_the_workspace_to_their_own_organisation_and_can_unlink_it()
    {
        await app.Owner.OpenAsync("/w/acme/settings");
        app.Owner.Page!.QuerySelector("#microsoft-panel")!.TextContent.Should().Contain(Contoso).And.Contain("Editor");

        await app.Owner.SubmitAndFollowAsync("form[action*='handler=UnbindTenant']");
        app.Owner.Messages().Should().Contain("now need an invitation");
        (await MicrosoftData.TenantOfAsync(app.Factory, "Acme")).Should().BeNull();
        app.Owner.Page!.QuerySelector("#microsoft-panel")!.TextContent.Should().Contain("first link your work or school Microsoft account");

        // Binding uses the tenant of the owner's own linked Microsoft account; nothing can be typed in.
        await app.Owner.LinkMicrosoftAsync(app.Microsoft, FakeMicrosoftUser.In(Contoso, "olive@contoso.com"));
        await app.Owner.OpenAsync("/w/acme/settings");
        await app.Owner.SubmitAndFollowAsync("form[action*='handler=BindTenant']");
        app.Owner.Messages().Should().Contain("can now join this workspace");
        (await MicrosoftData.TenantOfAsync(app.Factory, "Acme")).Should().Be(Contoso);

        await app.Owner.OpenAsync("/Account/Profile");
        await app.Owner.SubmitAndFollowAsync("form[action*='handler=UnlinkMicrosoft']");
    }

    [Fact]
    public async Task Admins_who_are_not_owners_cannot_change_the_linked_organisation()
    {
        using var admin = await app.Owner.AddMemberAsync(app.Factory, "adam@example.com", WorkspaceRole.Admin, "Adam");

        await admin.OpenAsync("/w/acme/settings");
        admin.Page!.QuerySelector("form[action*='handler=UnbindTenant']").Should().BeNull();
        var forced = await admin.PostAsync("/w/acme/settings?handler=UnbindTenant", new Dictionary<string, string?>());

        TestBrowser.Location(forced).Should().StartWith("/Account/AccessDenied");
        (await MicrosoftData.TenantOfAsync(app.Factory, "Acme")).Should().Be(Contoso);
    }

    [Fact]
    public async Task Two_workspaces_cannot_share_an_organisation_and_personal_accounts_cannot_be_linked()
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        var workspaces = scope.ServiceProvider.GetRequiredService<WorkspaceService>();
        var other = await accounts.CreateMicrosoftAccountAsync(
            new MicrosoftIdentity(Fabrikam, Guid.NewGuid().ToString("D"), "paul@fabrikam.com", "Paul"), "Paul's team", entraTenantId: null, TestContext.Current.CancellationToken);
        var workspaceId = (await workspaces.GetMembershipsAsync(other.User!.Id, TestContext.Current.CancellationToken))[0].WorkspaceId;

        (await workspaces.SetEntraTenantAsync(workspaceId, other.User.Id, Contoso.ToUpperInvariant(), TestContext.Current.CancellationToken))
            .Error.Should().Contain("Another workspace on this server");
        (await workspaces.SetEntraTenantAsync(workspaceId, other.User.Id, Nabu.Infrastructure.Configuration.EntraTenants.PersonalAccounts, TestContext.Current.CancellationToken))
            .Error.Should().Contain("not personal Microsoft accounts");
        (await workspaces.SetEntraTenantAsync(workspaceId, other.User.Id, Fabrikam, TestContext.Current.CancellationToken)).Succeeded.Should().BeTrue();
        (await workspaces.SetEntraTenantAsync(workspaceId, other.User.Id, null, TestContext.Current.CancellationToken)).Succeeded.Should().BeTrue();
    }
}

/// <summary>SEC-16: settings that change who may sign in, each on its own server.</summary>
public sealed class MicrosoftSignInSettingsTests(SqlServerFixture sql)
{
    [Fact]
    public async Task The_Microsoft_button_is_hidden_until_an_app_registration_is_configured()
    {
        await using var plain = new NabuAppFactory(sql.NewDatabaseConnectionString());
        plain.Settings["Authentication:Microsoft:Enabled"] = "true";
        using var browser = new TestBrowser(plain);

        await browser.OpenAsync("/Setup");

        browser.Page!.QuerySelector("#microsoft-sign-in").Should().BeNull();
        plain.Logs.AllText.Should().Contain("'Sign in with Microsoft' button is hidden");
        (await browser.PostAsync("/Account/ExternalLogin", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_redirect_to_Microsoft_uses_the_public_url_the_code_flow_and_PKCE()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.UseMicrosoft(fakeHandler: false);
        factory.Settings["PublicBaseUrl"] = "https://guides.example.org";
        factory.ServiceOverrides.Add(services => services.PostConfigure<OpenIdConnectOptions>(MicrosoftSignIn.Scheme, options =>
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(new OpenIdConnectConfiguration
            {
                Issuer = "https://login.microsoftonline.com/{tenantid}/v2.0",
                AuthorizationEndpoint = "https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize",
                TokenEndpoint = "https://login.microsoftonline.com/organizations/oauth2/v2.0/token",
            })));
        using var browser = new TestBrowser(factory);
        await browser.OpenAsync("/Setup");

        var response = await browser.SubmitAsync("#microsoft-sign-in");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = response.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).Should().Be("https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize");
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(location.Query);
        query["client_id"].ToString().Should().Be(ClientId);
        query["redirect_uri"].ToString().Should().Be("https://guides.example.org/signin-oidc", "absolute URLs come from PublicBaseUrl, not the Host header");
        query["response_type"].ToString().Should().Be("code");
        query["code_challenge_method"].ToString().Should().Be("S256");
        query["code_challenge"].ToString().Should().NotBeEmpty();
        query["scope"].ToString().Split(' ').Should().Contain(["openid", "profile", "email"]);
        query.Should().ContainKey("state").And.ContainKey("nonce");

        var options = factory.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(MicrosoftSignIn.Scheme);
        options.SignInScheme.Should().Be(IdentityConstants.ExternalScheme);
        options.SaveTokens.Should().BeFalse();
    }

    [Fact]
    public async Task The_login_key_from_a_Microsoft_token_is_tenant_and_object_id()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.UseMicrosoft(fakeHandler: false);
        var options = factory.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(MicrosoftSignIn.Scheme);
        await using var scope = factory.Services.CreateAsyncScope();

        var valid = await ValidateAsync(new Claim("sub", "pairwise-subject"), new Claim("tid", Contoso.ToUpperInvariant()), new Claim("oid", "11111111-0000-4000-8000-000000000009"), new Claim("email", "ann@contoso.com"));
        valid.Result.Should().BeNull();
        valid.Principal!.FindAll(ClaimTypes.NameIdentifier).Select(c => c.Value).Should().Equal($"{Contoso}:11111111-0000-4000-8000-000000000009");

        var missingObjectId = await ValidateAsync(new Claim("tid", Contoso), new Claim("email", "ann@contoso.com"));
        missingObjectId.Result!.Failure.Should().NotBeNull();

        async Task<TokenValidatedContext> ValidateAsync(params Claim[] claims)
        {
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            var scheme = new AuthenticationScheme(MicrosoftSignIn.Scheme, MicrosoftSignIn.DisplayName, typeof(OpenIdConnectHandler));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims.Append(new Claim(ClaimTypes.NameIdentifier, "pairwise-subject")), "AuthenticationTypes.Federation"));
            var context = new TokenValidatedContext(http, scheme, options, principal, new AuthenticationProperties())
            {
                ProtocolMessage = new OpenIdConnectMessage(),
                SecurityToken = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(),
            };
            await options.Events.TokenValidated(context);
            return context;
        }
    }

    [Theory]
    [InlineData(Contoso, Contoso)]
    [InlineData(Nabu.Infrastructure.Configuration.EntraTenants.PersonalAccounts, null)]
    public async Task The_first_Microsoft_user_needs_the_setup_code_and_owns_the_first_workspace(string tenant, string? boundTenant)
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var microsoft = factory.UseMicrosoft();
        using var browser = new TestBrowser(factory);

        await browser.SignInWithMicrosoftAsync(microsoft, FakeMicrosoftUser.In(tenant, "founder@contoso.com", "Fran Founder"), "/Setup");
        browser.PageUrl.Should().Be("/Setup");
        browser.Page!.QuerySelector("#microsoft-setup-form")!.TextContent.Should().Contain("founder@contoso.com");

        await browser.SubmitAndFollowAsync("#microsoft-setup-form", new Dictionary<string, string?>
        {
            ["MicrosoftInput.SetupCode"] = "AAAA-BBBB-CCCC",
            ["MicrosoftInput.WorkspaceName"] = "Contoso guides",
        });
        browser.Messages().Should().Contain("setup code is not correct");
        (await browser.MeAsync()).Should().BeNull();

        await browser.SubmitAndFollowAsync("#microsoft-setup-form", new Dictionary<string, string?>
        {
            ["MicrosoftInput.SetupCode"] = factory.SetupCode(),
            ["MicrosoftInput.WorkspaceName"] = "Contoso guides",
        });

        var me = await browser.MeAsync();
        me!.DisplayName.Should().Be("Fran Founder");
        me.Workspaces.Should().ContainSingle().Which.Role.Should().Be("Owner");
        (await MicrosoftData.TenantOfAsync(factory, "Contoso guides")).Should().Be(boundTenant);
        var user = await MicrosoftData.FindUserAsync(factory, "founder@contoso.com");
        user.HasPassword.Should().BeFalse();
        user.EmailConfirmed.Should().BeTrue();
    }

    [Fact]
    public async Task Organisations_outside_the_allow_list_are_refused_even_with_an_invitation()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        var microsoft = factory.UseMicrosoft();
        factory.Settings["Authentication:Microsoft:AllowedTenantIds:0"] = Contoso;
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        await owner.InviteAsync(factory, "fred@fabrikam.com", WorkspaceRole.Editor);
        using var browser = new TestBrowser(factory);

        await browser.SignInWithMicrosoftAsync(microsoft, FakeMicrosoftUser.In(Fabrikam, "fred@fabrikam.com"));

        browser.Page!.QuerySelector("#microsoft-sign-in-message")!.TextContent.Should().Contain("isn't allowed to sign in");
        (await browser.MeAsync()).Should().BeNull();
        (await MicrosoftData.UserExistsAsync(factory, "fred@fabrikam.com")).Should().BeFalse();
        factory.Logs.AllText.Should().Contain($"tenant {Fabrikam} is not in Authentication:Microsoft:AllowedTenantIds");

        // An allowed organisation with an invitation still gets in.
        await owner.InviteAsync(factory, "cara@contoso.com", WorkspaceRole.Editor);
        await browser.SignInWithMicrosoftAsync(microsoft, FakeMicrosoftUser.In(Contoso, "cara@contoso.com"));
        (await browser.MeAsync())!.Email.Should().Be("cara@contoso.com");

        // Linking a refused organisation's account is refused too.
        await owner.LinkMicrosoftAsync(microsoft, FakeMicrosoftUser.In(Fabrikam, "owner@fabrikam.com"));
        owner.Messages().Should().Contain("isn't allowed to sign in");
    }

    [Fact]
    public async Task With_automatic_joining_off_people_from_the_linked_organisation_still_need_an_invitation()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        var microsoft = factory.UseMicrosoft();
        factory.Settings["Authentication:Microsoft:AutoProvisionUsers"] = "false";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        await MicrosoftData.BindTenantAsync(factory, "Acme", Contoso);
        using var browser = new TestBrowser(factory);

        await browser.SignInWithMicrosoftAsync(microsoft, FakeMicrosoftUser.In(Contoso, "gail@contoso.com"));
        (await browser.MeAsync()).Should().BeNull();

        await owner.InviteAsync(factory, "gail@contoso.com", WorkspaceRole.Editor);
        await browser.SignInWithMicrosoftAsync(microsoft, FakeMicrosoftUser.In(Contoso, "gail@contoso.com"));
        (await browser.MeAsync())!.Workspaces.Should().ContainSingle().Which.Role.Should().Be("Editor");

        await owner.OpenAsync("/w/acme/settings");
        owner.Page!.QuerySelector("#microsoft-panel")!.TextContent.Should().Contain("still need an invitation");
    }
}

internal static class MicrosoftData
{
    public static async Task BindTenantAsync(NabuAppFactory factory, string workspaceName, string? tenantId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        await db.Workspaces.Where(w => w.Name == workspaceName)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.EntraTenantId, tenantId), TestContext.Current.CancellationToken);
    }

    public static async Task<string?> TenantOfAsync(NabuAppFactory factory, string workspaceName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Workspaces
            .Where(w => w.Name == workspaceName).Select(w => w.EntraTenantId).SingleAsync(TestContext.Current.CancellationToken);
    }

    public static async Task<bool> UserExistsAsync(NabuAppFactory factory, string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>().FindByEmailAsync(email) is not null;
    }

    public static async Task<(IReadOnlyList<(string Provider, string Key)> Logins, bool HasPassword, bool EmailConfirmed)> FindUserAsync(NabuAppFactory factory, string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var user = await users.FindByEmailAsync(email);
        user.Should().NotBeNull($"{email} should have an account");
        var logins = await users.GetLoginsAsync(user!);
        return ([.. logins.Select(l => (l.LoginProvider, l.ProviderKey))], await users.HasPasswordAsync(user!), user!.EmailConfirmed);
    }

    /// <summary>Links a Microsoft account from the profile page of the signed-in browser and loads the result.</summary>
    public static async Task LinkMicrosoftAsync(this TestBrowser browser, FakeMicrosoftAccounts accounts, FakeMicrosoftUser user)
    {
        accounts.Next = user;
        await browser.OpenAsync("/Account/Profile");
        var response = await browser.SubmitAsync("form[action*='handler=LinkMicrosoft']");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        await browser.OpenAsync(TestBrowser.Location(response));
    }
}
