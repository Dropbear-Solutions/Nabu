using System.Net;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Testcontainers.Keycloak;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// A real Keycloak, with the realm "nabu-test": a confidential client for Nabu and people whose email addresses are
/// verified (Kim, and Olive, who matches an existing Nabu account) or not (Una).
/// </summary>
public sealed class KeycloakFixture : IAsyncLifetime
{
    public const string Realm = "nabu-test";
    public const string ClientSecret = "test-client-secret";
    public const string Password = "Kc-passw0rd!";

    private readonly string _realmFile = Path.Combine(Path.GetTempPath(), "nabu-keycloak-" + Guid.NewGuid().ToString("N") + ".json");
    private KeycloakContainer? _container;

    public string Authority => new Uri(new Uri(_container!.GetBaseAddress()), $"realms/{Realm}").AbsoluteUri;

    public async ValueTask InitializeAsync()
    {
        static object Person(string username, string email, bool verified, string first, string last) => new
        {
            username,
            email,
            emailVerified = verified,
            firstName = first,
            lastName = last,
            enabled = true,
            requiredActions = Array.Empty<string>(),
            credentials = new[] { new { type = "password", value = Password, temporary = false } },
        };

        var realm = new
        {
            realm = Realm,
            enabled = true,
            sslRequired = "none",
            clients = new[]
            {
                new
                {
                    clientId = "nabu",
                    enabled = true,
                    protocol = "openid-connect",
                    publicClient = false,
                    secret = ClientSecret,
                    clientAuthenticatorType = "client-secret",
                    standardFlowEnabled = true,
                    directAccessGrantsEnabled = false,
                    redirectUris = new[] { new Uri(TestBrowser.BaseAddress, "/signin-oidc-keycloak").AbsoluteUri },
                    webOrigins = new[] { TestBrowser.BaseAddress.GetLeftPart(UriPartial.Authority) },
                },
            },
            users = new[]
            {
                Person("kim", "kim@keycloak.example", verified: true, "Kim", "Keycloak"),
                Person("una", "una@keycloak.example", verified: false, "Una", "Unverified"),
                Person("olive", "owner@example.com", verified: true, "Olive", "Owner"),
            },
        };
        await File.WriteAllTextAsync(_realmFile, JsonSerializer.Serialize(realm));
        _container = new KeycloakBuilder("quay.io/keycloak/keycloak:26.0.7").WithRealm(_realmFile).Build();
        await _container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        File.Delete(_realmFile);
    }

    /// <summary>
    /// Presses the Keycloak button (the form <paramref name="formSelector"/> on the browser's current page), signs in at
    /// Keycloak as <paramref name="username"/> in a browser of its own, and follows the way back into Nabu. Returns
    /// Nabu's last response: a redirect when signed in, the page with a message otherwise.
    /// </summary>
    public async Task<HttpResponseMessage> SignInAsync(TestBrowser browser, string username, string formSelector = "form.provider-sign-in[data-provider='keycloak']")
    {
        ArgumentNullException.ThrowIfNull(browser);
        var challenge = await browser.SubmitAsync(formSelector);
        challenge.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var authorize = challenge.Headers.Location!;
        authorize.AbsoluteUri.Should().StartWith(Authority, "Nabu sends the browser to Keycloak");

        // Keycloak marks its session cookie Secure even on plain http, which browsers accept on localhost but
        // HttpClient's cookie container never sends back: this browser carries Keycloak's cookies itself.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var keycloak = new HttpClient(handler);
        var page = await keycloak.GetAsync(authorize, TestContext.Current.CancellationToken);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        var cookies = string.Join("; ", page.Headers.TryGetValues("Set-Cookie", out var set) ? set.Select(c => c.Split(';', 2)[0]) : []);
        var login = new HtmlParser().ParseDocument(await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var action = login.QuerySelector("#kc-form-login")!.GetAttribute("action")!;
        using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(WebUtility.HtmlDecode(action)))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["credentialId"] = string.Empty }),
        };
        post.Headers.Add("Cookie", cookies);
        var posted = await keycloak.SendAsync(post, TestContext.Current.CancellationToken);
        // Keycloak answers with a page that posts the code back to Nabu (response_mode=form_post, the default of
        // ASP.NET Core's OpenID Connect handler); a browser submits it at once.
        var answer = new HtmlParser().ParseDocument(await posted.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var form = answer.QuerySelector("form[method='post' i]");
        if (posted.StatusCode != HttpStatusCode.OK || form is null)
        {
            var said = answer.QuerySelector("#input-error, #kc-error-message, .kc-feedback-text")?.TextContent.Trim();
            throw new InvalidOperationException($"Keycloak did not sign {username} in: {(int)posted.StatusCode} {said ?? answer.Title}");
        }

        var back = new Uri(WebUtility.HtmlDecode(form.GetAttribute("action")!));
        back.AbsoluteUri.Should().Be(new Uri(TestBrowser.BaseAddress, "/signin-oidc-keycloak").AbsoluteUri, "the redirect URI comes from PublicBaseUrl");
        var fields = form.QuerySelectorAll("input[name]").ToDictionary(i => i.GetAttribute("name")!, i => i.GetAttribute("value") ?? string.Empty);
        fields.Should().ContainKey("code");

        // Nabu's callback redeems the code with Keycloak (server to server), then hands over to the external login page.
        var callback = await browser.Client.PostAsync(new Uri(back.PathAndQuery, UriKind.Relative), new FormUrlEncodedContent(fields), TestContext.Current.CancellationToken);
        callback.StatusCode.Should().Be(HttpStatusCode.Redirect, await callback.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return await browser.GetAsync(TestBrowser.Location(callback));
    }
}

/// <summary>
/// SEC-04 (ADR 0036): sign-in with another OpenID Connect provider, against a real Keycloak: the authorization code
/// flow with PKCE and a client secret, the redirect URI from PublicBaseUrl, the provider's subject as the login key,
/// and the same account rules as Microsoft sign-in (an invitation for a verified address, never matching an existing
/// account by email, linking from the profile).
/// </summary>
public sealed class OpenIdConnectProviderTests(SqlServerFixture sql, KeycloakFixture keycloak) : IClassFixture<KeycloakFixture>, IAsyncLifetime
{
    private NabuAppFactory _factory = null!;
    private TestBrowser _owner = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _factory.Settings["Authentication:OpenIdConnect:Providers:keycloak:DisplayName"] = "Company SSO";
        _factory.Settings["Authentication:OpenIdConnect:Providers:keycloak:Authority"] = keycloak.Authority;
        _factory.Settings["Authentication:OpenIdConnect:Providers:keycloak:ClientId"] = "nabu";
        _factory.Settings["Authentication:OpenIdConnect:Providers:keycloak:ClientSecret"] = KeycloakFixture.ClientSecret;
        _factory.Settings["Authentication:OpenIdConnect:Providers:keycloak:RequireHttpsMetadata"] = "false";
        _owner = new TestBrowser(_factory);
        await _owner.SetupOwnerAsync(_factory);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task An_invited_person_joins_with_their_provider_account_and_signs_in_again_later()
    {
        await _owner.InviteAsync(_factory, "kim@keycloak.example", WorkspaceRole.Editor);

        using var kim = new TestBrowser(_factory);
        var login = await kim.OpenAsync("/Account/Login");
        login.QuerySelector("form.provider-sign-in[data-provider='keycloak'] button")!.TextContent.Should().Contain("Sign in with Company SSO");
        var signedIn = await keycloak.SignInAsync(kim, "kim");
        TestBrowser.Location(signedIn).Should().Be("/");
        var me = await kim.MeAsync();
        me!.DisplayName.Should().Be("Kim Keycloak");
        me.Workspaces.Should().ContainSingle().Which.Role.Should().Be("Editor");

        var (logins, hasPassword, emailConfirmed) = await MicrosoftData.FindUserAsync(_factory, "kim@keycloak.example");
        logins.Should().ContainSingle().Which.Provider.Should().Be("oidc-keycloak");
        logins[0].Key.Should().NotContain("@", "the login key is Keycloak's subject, never the email address");
        (hasPassword, emailConfirmed).Should().Be((false, true));
        (await _factory.EventsAsync("user.signed_in")).Should().Contain(e => e.Contains("\"method\":\"oidc-keycloak\"", StringComparison.Ordinal));

        // A second sign-in finds the account by the login, with no invitation needed.
        using var again = new TestBrowser(_factory);
        await again.OpenAsync("/Account/Login");
        TestBrowser.Location(await keycloak.SignInAsync(again, "kim")).Should().Be("/");
    }

    [Fact]
    public async Task An_address_the_provider_has_not_verified_never_gets_an_account()
    {
        await _owner.InviteAsync(_factory, "una@keycloak.example", WorkspaceRole.Viewer);

        using var una = new TestBrowser(_factory);
        await una.OpenAsync("/Account/Login");
        var refused = await keycloak.SignInAsync(una, "una");

        refused.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = new HtmlParser().ParseDocument(await refused.Content.ReadAsStringAsync(Ct));
        page.QuerySelector("#provider-sign-in-message")!.TextContent.Should().Contain("Your Company SSO account isn't linked to a Nabu account");
        page.QuerySelector("h1")!.TextContent.Should().Be("Sign in with Company SSO");
        (await MicrosoftData.UserExistsAsync(_factory, "una@keycloak.example")).Should().BeFalse();
    }

    [Fact]
    public async Task An_existing_account_is_linked_from_the_profile_and_never_by_matching_the_email()
    {
        // Keycloak's "olive" has the owner's verified address, but that is not enough to take the account.
        using var stranger = new TestBrowser(_factory);
        await stranger.OpenAsync("/Account/Login");
        (await keycloak.SignInAsync(stranger, "olive")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _factory.EventsAsync("user.sign_in_failed")).Should().Contain(e => e.Contains("oidc-keycloak", StringComparison.Ordinal) && e.Contains("refused", StringComparison.Ordinal));

        // Signed in with the password, the owner links Keycloak from the profile.
        await _owner.OpenAsync("/Account/Profile");
        var linked = await keycloak.SignInAsync(_owner, "olive", "form[action*='handler=LinkProvider']");
        TestBrowser.Location(linked).Should().StartWith("/Account/Profile");
        var profile = await _owner.OpenAsync("/Account/Profile");
        profile.QuerySelector(".provider-link[data-provider='keycloak']")!.TextContent.Should().Contain("Linked. You can sign in with Company SSO.");
        (await _factory.EventsAsync("user.login_linked")).Should().Contain(e => e.Contains("oidc-keycloak", StringComparison.Ordinal));

        using var olive = new TestBrowser(_factory);
        await olive.OpenAsync("/Account/Login");
        TestBrowser.Location(await keycloak.SignInAsync(olive, "olive")).Should().Be("/");
        (await olive.MeAsync())!.Email.Should().Be("owner@example.com");

        // Unlinking is allowed: the owner still has a password.
        await _owner.OpenAsync("/Account/Profile");
        await _owner.SubmitAsync("form[action*='handler=UnlinkProvider']");
        (await MicrosoftData.FindUserAsync(_factory, "owner@example.com")).Logins.Should().BeEmpty();
    }

    [Fact]
    public async Task The_first_account_of_a_new_server_can_be_made_with_the_provider()
    {
        await using var fresh = new NabuAppFactory(sql.NewDatabaseConnectionString());
        foreach (var (key, value) in _factory.Settings)
        {
            fresh.Settings[key] = value;
        }

        fresh.Settings["Authentication:LocalAccounts:Enabled"] = "false";
        using var first = new TestBrowser(fresh);
        await first.OpenAsync("/Setup");
        var setup = await keycloak.SignInAsync(first, "kim");
        TestBrowser.Location(setup).Should().Be("/Setup", "the setup code is still needed");

        var page = await first.OpenAsync("/Setup");
        page.QuerySelector("#provider-setup-form")!.TextContent.Should().Contain("kim@keycloak.example");
        var created = await first.SubmitAsync("#provider-setup-form", new Dictionary<string, string?>
        {
            ["MicrosoftInput.SetupCode"] = fresh.SetupCode(),
            ["MicrosoftInput.WorkspaceName"] = "Keycloak Co",
        });
        TestBrowser.Location(created).Should().Be("/");
        (await first.MeAsync())!.Workspaces.Should().ContainSingle().Which.Role.Should().Be("Owner");
        await using var scope = fresh.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        (await users.GetLoginsAsync((await users.FindByEmailAsync("kim@keycloak.example"))!)).Should().ContainSingle().Which.LoginProvider.Should().Be("oidc-keycloak");
    }
}
