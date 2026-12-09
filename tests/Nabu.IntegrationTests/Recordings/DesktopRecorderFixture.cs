using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Recordings;

/// <summary>
/// DSK-06 (ADR 0068): a server with <c>Features:DesktopUpload</c> on. Workspace "Acme": Olive (Owner), Ada (Admin) and
/// Ed (Editor), who records with the desktop recorder; Vic (Viewer). The recorder signs in as a native app does (RFC
/// 8252): the authorization code flow with PKCE, the code sent to a loopback address on a port of its choosing.
/// </summary>
public sealed class DesktopRecorderFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Acme = "Acme";
    public const string Olive = "owner@example.com";
    public const string Ada = "ada@example.com";
    public const string Ed = "ed@example.com";
    public const string Vic = "vic@example.com";
    public const string ClientId = "nabu-desktop";

    private readonly Dictionary<string, TestBrowser> _browsers = [];
    private readonly Dictionary<string, string> _tokens = [];

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public TestBrowser Browser(string email) => _browsers[email];

    /// <summary>A bearer client with the desktop recorder's access token for a person.</summary>
    public async Task<HttpClient> RecorderAsync(string email)
    {
        if (!_tokens.TryGetValue(email, out var token))
        {
            var (code, verifier, redirect) = await AuthorizeAsync(Browser(email), port: 49152 + _tokens.Count);
            var response = await ExchangeAsync(code, verifier, redirect);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            token = (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("access_token").GetString()!;
            _tokens[email] = token;
        }

        return Factory.BearerClient(token);
    }

    /// <summary>Starts the desktop recorder's sign-in in <paramref name="browser"/>; returns the code sent to the loopback address.</summary>
    public static async Task<(string Code, string Verifier, string RedirectUri)> AuthorizeAsync(TestBrowser browser, int port, string host = "127.0.0.1")
    {
        ArgumentNullException.ThrowIfNull(browser);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var redirect = $"http://{host}:{port}/";
        var authorize = await browser.GetAsync(Authorize(redirect, verifier));
        authorize.StatusCode.Should().Be(HttpStatusCode.Redirect, await authorize.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var location = authorize.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).Should().Be(redirect, "the code goes to the port the recorder listens on");
        var code = QueryHelpers.ParseQuery(location.Query)["code"].ToString();
        code.Should().NotBeEmpty();
        return (code, verifier, redirect);
    }

    /// <summary>The address of the desktop recorder's authorization request.</summary>
    public static string Authorize(string redirectUri, string verifier) => QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
    {
        ["client_id"] = ClientId,
        ["redirect_uri"] = redirectUri,
        ["response_type"] = "code",
        ["scope"] = "openid offline_access profile email nabu.api",
        ["state"] = "state",
        ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
        ["code_challenge_method"] = "S256",
    });

    public async Task<HttpResponseMessage> ExchangeAsync(string code, string verifier, string redirectUri)
    {
        using var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://nabu.test/"), AllowAutoRedirect = false, HandleCookies = false });
        return await client.PostAsync(new Uri("/connect/token", UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = ClientId,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = verifier,
        }), TestContext.Current.CancellationToken);
    }

    public async Task<HttpResponseMessage> RefreshAsync(string refreshToken)
    {
        using var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://nabu.test/"), AllowAutoRedirect = false, HandleCookies = false });
        return await client.PostAsync(new Uri("/connect/token", UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = ClientId,
            ["refresh_token"] = refreshToken,
        }), TestContext.Current.CancellationToken);
    }

    public async ValueTask InitializeAsync()
    {
        Factory.Settings["Features:DesktopUpload"] = "true";
        var owner = new TestBrowser(Factory);
        await owner.SetupOwnerAsync(Factory, Olive, Acme);
        _browsers[Olive] = owner;
        _browsers[Ada] = await owner.AddMemberAsync(Factory, Ada, WorkspaceRole.Admin);
        _browsers[Ed] = await owner.AddMemberAsync(Factory, Ed, WorkspaceRole.Editor);
        _browsers[Vic] = await owner.AddMemberAsync(Factory, Vic, WorkspaceRole.Viewer);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        await Factory.DisposeAsync();
    }

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
