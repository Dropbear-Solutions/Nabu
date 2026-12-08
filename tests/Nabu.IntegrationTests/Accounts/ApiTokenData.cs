using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>SEC-08: personal access tokens and API keys made through their pages, and API calls made with them.</summary>
public static class ApiTokenData
{
    private static readonly HtmlParser Parser = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Makes a personal access token on the tokens page of <paramref name="browser"/>'s person; returns the page's response.</summary>
    public static async Task<HttpResponseMessage> PostTokenFormAsync(this TestBrowser browser, string name, IEnumerable<string> scopes, int days = 90, Guid? workspaceId = null)
    {
        ArgumentNullException.ThrowIfNull(browser);
        await browser.OpenAsync("/Account/Tokens");
        return await PostFormAsync(browser, "#create-token",
        [
            new("Input.Name", name),
            .. scopes.Select(s => new KeyValuePair<string, string>("Input.Scopes", s)),
            new("Input.Days", days.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("Input.WorkspaceId", workspaceId?.ToString() ?? string.Empty),
        ]);
    }

    /// <summary>Makes a personal access token and returns it, as the page shows it once.</summary>
    public static async Task<string> CreateTokenAsync(this TestBrowser browser, string name, IEnumerable<string> scopes, int days = 90, Guid? workspaceId = null)
    {
        var response = await browser.PostTokenFormAsync(name, scopes, days, workspaceId);
        return await SecretInAsync(response);
    }

    /// <summary>Makes a workspace API key on the keys page of <paramref name="slug"/>; returns the page's response.</summary>
    public static async Task<HttpResponseMessage> PostKeyFormAsync(this TestBrowser admin, string slug, string name, WorkspaceRole role, IEnumerable<string> scopes, int days = 365)
    {
        ArgumentNullException.ThrowIfNull(admin);
        await admin.OpenAsync($"/w/{slug}/apikeys");
        return await PostFormAsync(admin, "#create-key",
        [
            new("Input.Name", name),
            new("Input.Role", role.ToString()),
            .. scopes.Select(s => new KeyValuePair<string, string>("Input.Scopes", s)),
            new("Input.Days", days.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ]);
    }

    /// <summary>Makes a workspace API key and returns it, as the page shows it once.</summary>
    public static async Task<string> CreateKeyAsync(this TestBrowser admin, string slug, string name, WorkspaceRole role, IEnumerable<string> scopes, int days = 365)
    {
        var response = await admin.PostKeyFormAsync(slug, name, role, scopes, days);
        return await SecretInAsync(response);
    }

    /// <summary>The token or key a page shows once after making it.</summary>
    public static async Task<string> SecretInAsync(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var html = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, html);
        response.Headers.CacheControl?.NoStore.Should().BeTrue("the page with the token is never cached");
        var document = Parser.ParseDocument(html);
        var field = document.QuerySelector("#new-secret-value") as IHtmlInputElement;
        field.Should().NotBeNull("the page shows the new token once: " + string.Join(" | ", document.QuerySelectorAll(".alert").Select(a => a.TextContent.Trim())));
        return field!.Value;
    }

    /// <summary>A request to the API with <paramref name="token"/> as the bearer token, naming a workspace when given.</summary>
    public static async Task<HttpResponseMessage> ApiAsync(this NabuAppFactory factory, string token, HttpMethod method, string url, object? body = null, Guid? workspaceId = null)
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = TestBrowser.BaseAddress, AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(method, new Uri(url, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (workspaceId is { } id)
        {
            request.Headers.Add("X-Nabu-Workspace", id.ToString());
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(request, Ct);
    }

    public static Task<HttpResponseMessage> ApiGetAsync(this NabuAppFactory factory, string token, string url, Guid? workspaceId = null) =>
        factory.ApiAsync(token, HttpMethod.Get, url, workspaceId: workspaceId);

    /// <summary>The stored row of a token, found by its hash, as the server finds it.</summary>
    public static Task<ApiToken> TokenRowAsync(this NabuAppFactory factory, string token) =>
        GuideData.QueryAsync(factory, db =>
        {
            var hash = ApiTokenSecret.Hash(token);
            return db.ApiTokens.AsNoTracking().SingleAsync(t => t.TokenHash == hash, Ct);
        });

    /// <summary>Posts a form of the current page with exactly these fields (a name may repeat) and its antiforgery token.</summary>
    private static async Task<HttpResponseMessage> PostFormAsync(TestBrowser browser, string formSelector, IReadOnlyList<KeyValuePair<string, string>> fields)
    {
        var form = browser.Page!.QuerySelector(formSelector) as IHtmlFormElement;
        form.Should().NotBeNull($"the page should have the form {formSelector}");
        var antiforgery = form!.QuerySelector("input[name='__RequestVerificationToken']")!.GetAttribute("value")!;
        var action = WebUtility.HtmlDecode(form.GetAttribute("action")!);
        using var content = new FormUrlEncodedContent([.. fields, new("__RequestVerificationToken", antiforgery)]);
        return await browser.Client.PostAsync(new Uri(action, UriKind.Relative), content, Ct);
    }
}
