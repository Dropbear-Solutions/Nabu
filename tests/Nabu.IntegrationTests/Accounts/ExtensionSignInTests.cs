using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>Class fixture: the extension's redirect URI configured, Microsoft sign-in (fake handler) and a local owner.</summary>
public sealed class ExtensionFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string RedirectUri = "https://abcdefghijklmnopabcdefghijklmnop.chromiumapp.org/";

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public FakeMicrosoftAccounts Microsoft { get; private set; } = null!;

    public TestBrowser Owner { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Factory.Settings["Authentication:Extension:RedirectUris:0"] = RedirectUri;
        Microsoft = Factory.UseMicrosoft();
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory);
        await MicrosoftData.BindTenantAsync(Factory, "Acme", FakeMicrosoft.Contoso);
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>
/// SEC-09: the browser extension signs in with the OAuth 2.0 authorization code flow and PKCE against Nabu's own
/// OpenID Connect server. It never sees a password; the person signs in on the normal web login page.
/// </summary>
public sealed class ExtensionSignInTests(ExtensionFixture app) : IClassFixture<ExtensionFixture>
{
    private const string Scopes = "openid offline_access profile email nabu.api";

    [Fact]
    public async Task The_extension_signs_in_through_the_web_login_page_and_calls_the_API()
    {
        using var browser = new TestBrowser(app.Factory);
        var pkce = Pkce.Create();

        // Not signed in: the authorize endpoint sends the person to the normal login page and back.
        var start = await browser.GetAsync(AuthorizeUrl(pkce.Challenge));
        start.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var login = TestBrowser.Location(start);
        login.Should().StartWith("/Account/Login?ReturnUrl=%2Fconnect%2Fauthorize");
        await browser.OpenAsync(login);
        var signedIn = await browser.SubmitAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = "owner@example.com", ["Input.Password"] = AccountScenarios.Password });
        TestBrowser.Location(signedIn).Should().StartWith("/connect/authorize?");

        var code = await AuthorizeAsync(browser, TestBrowser.Location(signedIn));
        var tokens = await RedeemAsync(code, pkce.Verifier);

        tokens.GetProperty("token_type").GetString().Should().Be("Bearer");
        tokens.GetProperty("expires_in").GetInt32().Should().BeInRange(1, 15 * 60);
        tokens.GetProperty("refresh_token").GetString().Should().NotBeNullOrEmpty();
        var accessToken = tokens.GetProperty("access_token").GetString()!;
        accessToken.Split('.').Should().HaveCount(5, "access tokens are encrypted (JWE), so the extension cannot read or alter them");

        var me = await GetMeAsync(accessToken);
        me.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await me.Content.ReadFromJsonAsync<Me>(TestContext.Current.CancellationToken);
        body!.Email.Should().Be("owner@example.com");
        body.Workspaces.Should().ContainSingle().Which.Role.Should().Be("Owner");
    }

    [Fact]
    public async Task People_who_use_Microsoft_sign_in_through_the_same_page()
    {
        using var browser = new TestBrowser(app.Factory);
        var pkce = Pkce.Create();
        var login = TestBrowser.Location(await browser.GetAsync(AuthorizeUrl(pkce.Challenge)));
        app.Microsoft.Next = FakeMicrosoftUser.In(FakeMicrosoft.Contoso, "erin@contoso.com");
        await browser.OpenAsync(login);

        var challenge = await browser.SubmitAsync("#microsoft-sign-in");
        var callback = await browser.GetAsync(TestBrowser.Location(challenge));
        TestBrowser.Location(callback).Should().StartWith("/connect/authorize?");
        var code = await AuthorizeAsync(browser, TestBrowser.Location(callback));
        var tokens = await RedeemAsync(code, pkce.Verifier);

        var me = await (await GetMeAsync(tokens.GetProperty("access_token").GetString()!)).Content.ReadFromJsonAsync<Me>(TestContext.Current.CancellationToken);
        me!.Email.Should().Be("erin@contoso.com");
    }

    [Fact]
    public async Task The_login_page_lets_its_form_redirect_on_to_the_extension()
    {
        using var browser = new TestBrowser(app.Factory);

        var response = await browser.GetAsync("/Account/Login");

        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        policy.Split(';').Select(d => d.Trim()).Should().Contain(d => d.StartsWith("form-action ", StringComparison.Ordinal)
            && d.Contains("'self'", StringComparison.Ordinal)
            && d.Contains("https://abcdefghijklmnopabcdefghijklmnop.chromiumapp.org", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Codes_are_never_sent_to_a_redirect_uri_that_is_not_configured()
    {
        var response = await app.Owner.GetAsync(AuthorizeUrl(Pkce.Create().Challenge, redirectUri: "https://evil.example.com/callback"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.Location.Should().BeNull();
    }

    [Fact]
    public async Task PKCE_is_required()
    {
        var response = await app.Owner.GetAsync(AuthorizeUrl(challenge: null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.Location.Should().BeNull("no code is issued");
        app.Factory.Logs.AllText.Should().Contain("'code_challenge'");
    }

    [Fact]
    public async Task Without_a_session_prompt_none_returns_login_required()
    {
        using var browser = new TestBrowser(app.Factory);

        var response = await browser.GetAsync(AuthorizeUrl(Pkce.Create().Challenge) + "&prompt=none");

        RedirectQuery(response)["error"].ToString().Should().Be("login_required");
    }

    [Fact]
    public async Task A_code_works_once_and_only_with_its_verifier()
    {
        var pkce = Pkce.Create();
        var code = await AuthorizeAsync(app.Owner, AuthorizeUrl(pkce.Challenge));

        (await TokenAsync(CodeGrant(code, Pkce.Create().Verifier))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var another = Pkce.Create();
        var secondCode = await AuthorizeAsync(app.Owner, AuthorizeUrl(another.Challenge));
        (await TokenAsync(CodeGrant(secondCode, another.Verifier))).StatusCode.Should().Be(HttpStatusCode.OK);
        var replay = await TokenAsync(CodeGrant(secondCode, another.Verifier));
        replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorOf(replay)).Should().Be("invalid_grant");
    }

    [Fact]
    public async Task Refreshing_stops_when_the_account_is_locked_or_its_password_changes()
    {
        using var rita = await app.Owner.AddMemberAsync(app.Factory, "rita@example.com", WorkspaceRole.Editor, "Rita");
        var refreshToken = await SignInExtensionAsync(rita);

        var refreshed = await TokenAsync(RefreshGrant(refreshToken));
        refreshed.StatusCode.Should().Be(HttpStatusCode.OK);
        refreshToken = (await refreshed.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("refresh_token").GetString()!;

        await WithUserAsync("rita@example.com", (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1)));
        (await ErrorOf(await TokenAsync(RefreshGrant(refreshToken)))).Should().Be("invalid_grant");

        await WithUserAsync("rita@example.com", (users, user) => users.SetLockoutEndDateAsync(user, null));
        refreshToken = await SignInExtensionAsync(rita);
        await WithUserAsync("rita@example.com", (users, user) => users.ChangePasswordAsync(user, AccountScenarios.Password, "Another-Horse-43"));
        (await ErrorOf(await TokenAsync(RefreshGrant(refreshToken)))).Should().Be("invalid_grant");
    }

    [Fact]
    public async Task A_revoked_refresh_token_cannot_be_used()
    {
        var refreshToken = await SignInExtensionAsync(app.Owner);

        var revoke = await TokenClient().PostAsync(new Uri("/connect/revoke", UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "nabu-extension",
            ["token"] = refreshToken,
            ["token_type_hint"] = "refresh_token",
        }), TestContext.Current.CancellationToken);

        revoke.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ErrorOf(await TokenAsync(RefreshGrant(refreshToken)))).Should().Be("invalid_grant");
    }

    [Fact]
    public async Task Bearer_tokens_work_only_on_the_API_and_bad_ones_are_rejected()
    {
        var pkce = Pkce.Create();
        var tokens = await RedeemAsync(await AuthorizeAsync(app.Owner, AuthorizeUrl(pkce.Challenge)), pkce.Verifier);
        using var client = TokenClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.GetProperty("access_token").GetString());

        var page = await client.GetAsync(new Uri("/Account/Profile", UriKind.Relative), TestContext.Current.CancellationToken);
        TestBrowser.Location(page).Should().StartWith("/Account/Login", "pages only accept the sign-in cookie");

        var forged = await GetMeAsync("not-a-token");
        forged.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        forged.Headers.WwwAuthenticate.ToString().Should().StartWith("Bearer");
    }

    [Fact]
    public async Task An_access_token_without_the_API_scope_is_refused_by_the_API()
    {
        var pkce = Pkce.Create();
        var code = await AuthorizeAsync(app.Owner, AuthorizeUrl(pkce.Challenge, scopes: "openid profile"));
        var tokens = await RedeemAsync(code, pkce.Verifier);

        (await GetMeAsync(tokens.GetProperty("access_token").GetString()!)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Discovery_uses_the_public_url()
    {
        var configuration = await TokenClient().GetFromJsonAsync<JsonElement>("/.well-known/openid-configuration", TestContext.Current.CancellationToken);

        configuration.GetProperty("issuer").GetString().Should().Be("https://nabu.test/");
        configuration.GetProperty("authorization_endpoint").GetString().Should().Be("https://nabu.test/connect/authorize");
        configuration.GetProperty("token_endpoint").GetString().Should().Be("https://nabu.test/connect/token");
        configuration.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(e => e.GetString()).Should().Equal("S256");
        configuration.GetProperty("grant_types_supported").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo(["authorization_code", "refresh_token"]);
    }

    [Fact]
    public async Task Tokens_stay_valid_after_a_restart()
    {
        var pkce = Pkce.Create();
        var tokens = await RedeemAsync(await AuthorizeAsync(app.Owner, AuthorizeUrl(pkce.Challenge)), pkce.Verifier);

        await using var restarted = new NabuAppFactory(app.Factory.ConnectionString);
        restarted.Settings["Authentication:Extension:RedirectUris:0"] = ExtensionFixture.RedirectUri;
        using var client = restarted.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://nabu.test/"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.GetProperty("access_token").GetString());

        (await client.GetAsync(new Uri("/api/v1/me", UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static string AuthorizeUrl(string? challenge, string redirectUri = ExtensionFixture.RedirectUri, string scopes = Scopes)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["client_id"] = "nabu-extension",
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = scopes,
            ["state"] = "opaque-state",
        };
        if (challenge is not null)
        {
            parameters["code_challenge"] = challenge;
            parameters["code_challenge_method"] = "S256";
        }

        return QueryHelpers.AddQueryString("/connect/authorize", parameters);
    }

    /// <summary>Calls the authorize endpoint as a signed-in browser and returns the code sent to the extension.</summary>
    private static async Task<string> AuthorizeAsync(TestBrowser browser, string url)
    {
        var query = RedirectQuery(await browser.GetAsync(url));
        query["state"].ToString().Should().Be("opaque-state");
        query["iss"].ToString().Should().Be("https://nabu.test/");
        return query["code"].ToString();
    }

    private static Dictionary<string, Microsoft.Extensions.Primitives.StringValues> RedirectQuery(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = response.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).Should().Be(ExtensionFixture.RedirectUri);
        return QueryHelpers.ParseQuery(location.Query);
    }

    private async Task<string> SignInExtensionAsync(TestBrowser browser)
    {
        var pkce = Pkce.Create();
        var tokens = await RedeemAsync(await AuthorizeAsync(browser, AuthorizeUrl(pkce.Challenge)), pkce.Verifier);
        return tokens.GetProperty("refresh_token").GetString()!;
    }

    private async Task<JsonElement> RedeemAsync(string code, string verifier)
    {
        var response = await TokenAsync(CodeGrant(code, verifier));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    private static Dictionary<string, string> CodeGrant(string code, string verifier) => new()
    {
        ["grant_type"] = "authorization_code",
        ["client_id"] = "nabu-extension",
        ["code"] = code,
        ["redirect_uri"] = ExtensionFixture.RedirectUri,
        ["code_verifier"] = verifier,
    };

    private static Dictionary<string, string> RefreshGrant(string refreshToken) => new()
    {
        ["grant_type"] = "refresh_token",
        ["client_id"] = "nabu-extension",
        ["refresh_token"] = refreshToken,
    };

    private async Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> form)
    {
        using var client = TokenClient();
        return await client.PostAsync(new Uri("/connect/token", UriKind.Relative), new FormUrlEncodedContent(form), TestContext.Current.CancellationToken);
    }

    private async Task<HttpResponseMessage> GetMeAsync(string accessToken)
    {
        using var client = TokenClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.GetAsync(new Uri("/api/v1/me", UriKind.Relative), TestContext.Current.CancellationToken);
    }

    /// <summary>A client like the extension's background worker: no cookies.</summary>
    private HttpClient TokenClient() => app.Factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://nabu.test/"),
        AllowAutoRedirect = false,
        HandleCookies = false,
    });

    private static async Task<string?> ErrorOf(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("error").GetString();
    }

    private async Task WithUserAsync(string email, Func<UserManager<NabuUser>, NabuUser, Task<IdentityResult>> change)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var result = await change(users, (await users.FindByEmailAsync(email))!);
        result.Succeeded.Should().BeTrue();
    }

    private sealed record Pkce(string Verifier, string Challenge)
    {
        public static Pkce Create()
        {
            var verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            return new Pkce(verifier, Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
        }

        private static string Base64UrlEncode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
