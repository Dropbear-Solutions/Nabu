using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>
/// Gets an access token the way the browser extension does (SEC-09: authorization code + PKCE through the web
/// sign-in), so API tests can call as a bearer client. The factory must allow <see cref="RedirectUri"/>.
/// </summary>
public static class ExtensionTokens
{
    public const string RedirectUri = "https://abcdefghijklmnopabcdefghijklmnop.chromiumapp.org/";

    /// <summary>Allows the test extension's redirect URI on <paramref name="factory"/> (before it starts).</summary>
    public static void AllowExtension(this NabuAppFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        factory.Settings["Authentication:Extension:RedirectUris:0"] = RedirectUri;
    }

    /// <summary>An access token for the person signed in to <paramref name="browser"/>.</summary>
    public static async Task<string> AccessTokenAsync(this NabuAppFactory factory, TestBrowser browser)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(browser);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authorize = await browser.GetAsync(QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = "nabu-extension",
            ["redirect_uri"] = RedirectUri,
            ["response_type"] = "code",
            ["scope"] = "openid offline_access profile email nabu.api",
            ["state"] = "state",
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        }));
        authorize.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var code = QueryHelpers.ParseQuery(authorize.Headers.Location!.Query)["code"].ToString();
        code.Should().NotBeEmpty();

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://nabu.test/"), AllowAutoRedirect = false, HandleCookies = false });
        var response = await client.PostAsync(new Uri("/connect/token", UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "nabu-extension",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
        }), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var tokens = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        return tokens.GetProperty("access_token").GetString()!;
    }

    /// <summary>A cookie-less client that sends <paramref name="accessToken"/>, like the extension's background worker.</summary>
    public static HttpClient BearerClient(this NabuAppFactory factory, string accessToken)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://nabu.test/"), AllowAutoRedirect = false, HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
