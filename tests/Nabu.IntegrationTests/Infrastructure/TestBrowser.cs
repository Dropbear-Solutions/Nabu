using System.Net;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>
/// Drives Razor Pages like a browser without JavaScript: keeps cookies, reads forms (including the antiforgery
/// token) with AngleSharp and posts them. Redirects are not followed automatically so tests can assert them.
/// </summary>
public sealed class TestBrowser : IDisposable
{
    private static readonly HtmlParser Parser = new();

    public TestBrowser(NabuAppFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        // Redirects are not followed; cookies are kept in a jar other clients (such as SignalR's) can share.
        Client = factory.CreateDefaultClient(BaseAddress, new CookieContainerHandler(Cookies));
    }

    public static Uri BaseAddress { get; } = new("https://nabu.test/");

    public HttpClient Client { get; }

    /// <summary>The browser's cookies, sign-in cookie included.</summary>
    public CookieContainer Cookies { get; } = new();

    /// <summary>The page last loaded with <see cref="OpenAsync"/>.</summary>
    public IHtmlDocument? Page { get; private set; }

    public string? PageUrl { get; private set; }

    public Task<HttpResponseMessage> GetAsync(string url) => Client.GetAsync(new Uri(url, UriKind.Relative), TestContext.Current.CancellationToken);

    /// <summary>GETs a page, following redirects, and expects 200.</summary>
    public async Task<IHtmlDocument> OpenAsync(string url)
    {
        var response = await GetAsync(url);
        for (var i = 0; i < 5 && IsRedirect(response.StatusCode); i++)
        {
            url = Location(response);
            response = await GetAsync(url);
        }

        response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {url} should succeed");
        PageUrl = url;
        Page = Parser.ParseDocument(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return Page;
    }

    /// <summary>Fills and submits a form on the current page (chosen by CSS selector) and returns the raw response.</summary>
    public Task<HttpResponseMessage> SubmitAsync(string formSelector, IReadOnlyDictionary<string, string?>? values = null, (string Field, string FileName, byte[] Content, string ContentType)? file = null)
    {
        Page.Should().NotBeNull("open a page first");
        var form = Page!.QuerySelector(formSelector) as IHtmlFormElement;
        form.Should().NotBeNull($"the page {PageUrl} should have a form matching '{formSelector}'");
        return SubmitAsync(form!, values, file);
    }

    /// <summary>The forms on the current page matching <paramref name="selector"/> whose closest table row or card contains <paramref name="text"/>.</summary>
    public IHtmlFormElement FormNear(string selector, string text)
    {
        var forms = Page!.QuerySelectorAll(selector).OfType<IHtmlFormElement>()
            .Where(f => (f.Closest("tr") ?? f.Closest(".card") ?? f).TextContent.Contains(text, StringComparison.Ordinal))
            .ToList();
        forms.Should().ContainSingle($"one '{selector}' form near '{text}' on {PageUrl}");
        return forms[0];
    }

    public async Task<HttpResponseMessage> SubmitAsync(IHtmlFormElement form, IReadOnlyDictionary<string, string?>? values = null, (string Field, string FileName, byte[] Content, string ContentType)? file = null)
    {
        ArgumentNullException.ThrowIfNull(form);
        var fields = ReadFields(form);
        foreach (var (name, value) in values ?? new Dictionary<string, string?>())
        {
            fields[name] = value;
        }

        var action = form.GetAttribute("action");
        var target = string.IsNullOrEmpty(action) ? PageUrl! : WebUtility.HtmlDecode(action);
        HttpContent content;
        if (file is { } upload)
        {
            var multipart = new MultipartFormDataContent();
            foreach (var (name, value) in fields)
            {
                multipart.Add(new StringContent(value ?? string.Empty), name);
            }

            var fileContent = new ByteArrayContent(upload.Content);
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(upload.ContentType);
            multipart.Add(fileContent, upload.Field, upload.FileName);
            content = multipart;
        }
        else
        {
            content = new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value ?? string.Empty)));
        }

        return await Client.PostAsync(new Uri(target, UriKind.Relative), content, TestContext.Current.CancellationToken);
    }

    /// <summary>Posts fields to any URL with the antiforgery token from the current page (like a hand-crafted form).</summary>
    public async Task<HttpResponseMessage> PostAsync(string url, IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var token = Page?.QuerySelector("input[name='__RequestVerificationToken']")?.GetAttribute("value");
        token.Should().NotBeNull("the current page should carry an antiforgery token");
        var fields = values.Select(v => new KeyValuePair<string, string>(v.Key, v.Value ?? string.Empty))
            .Append(new KeyValuePair<string, string>("__RequestVerificationToken", token!));
        return await Client.PostAsync(new Uri(url, UriKind.Relative), new FormUrlEncodedContent(fields), TestContext.Current.CancellationToken);
    }

    /// <summary>The antiforgery token the layout puts in a meta tag for jQuery (SEC-14), read from the home page.</summary>
    public async Task<string> AntiforgeryTokenAsync()
    {
        var token = Page?.QuerySelector("meta[name='request-verification-token']")?.GetAttribute("content");
        if (token is null)
        {
            var page = await OpenAsync("/");
            token = page.QuerySelector("meta[name='request-verification-token']")?.GetAttribute("content");
        }

        token.Should().NotBeNullOrEmpty("signed-in pages carry the antiforgery token for API calls");
        return token!;
    }

    /// <summary>Calls the JSON API with the browser's cookies, sending the antiforgery header like <c>window.nabu.api</c>.</summary>
    public async Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string url, object? body = null, bool antiforgery = true, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(url, UriKind.Relative));
        if (body is not null)
        {
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        }

        if (antiforgery)
        {
            request.Headers.Add("RequestVerificationToken", await AntiforgeryTokenAsync());
        }

        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.Add(name, value);
        }

        return await Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Submits a form and loads the resulting page (following a redirect, or re-rendering on 200).</summary>
    public async Task<IHtmlDocument> SubmitAndFollowAsync(string formSelector, IReadOnlyDictionary<string, string?>? values = null)
    {
        var response = await SubmitAsync(formSelector, values);
        if (IsRedirect(response.StatusCode))
        {
            return await OpenAsync(Location(response));
        }

        response.StatusCode.Should().Be(HttpStatusCode.OK, $"posting {formSelector} on {PageUrl} should succeed");
        Page = Parser.ParseDocument(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return Page;
    }

    public static bool IsRedirect(HttpStatusCode status) => (int)status is >= 300 and < 400;

    public static string Location(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var location = response.Headers.Location!;
        return location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
    }

    /// <summary>Text of the page's alerts and validation messages, for assertions.</summary>
    public string Messages() => string.Join(" | ", Page!.QuerySelectorAll(".alert, .text-danger, .invalid-feedback:not(:empty)").Select(e => e.TextContent.Trim()));

    public void Dispose() => Client.Dispose();

    private static Dictionary<string, string?> ReadFields(IHtmlFormElement form)
    {
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var element in form.Elements)
        {
            switch (element)
            {
                case IHtmlInputElement input when !string.IsNullOrEmpty(input.Name):
                    if (input.Type is "submit" or "button" or "file" || (input.Type is "checkbox" or "radio" && !input.IsChecked))
                    {
                        continue;
                    }

                    // A checked box comes before the hidden "false" ASP.NET adds after it with the same name. A browser
                    // sends both and model binding takes the first, so the first value wins here too.
                    if (input.Type is "checkbox" or "hidden" && fields.ContainsKey(input.Name!))
                    {
                        continue;
                    }

                    fields[input.Name!] = input.Type == "checkbox" ? (input.Value is { Length: > 0 } v ? v : "on") : input.Value;
                    break;
                case IHtmlSelectElement select when !string.IsNullOrEmpty(select.Name):
                    fields[select.Name!] = select.SelectedOptions.Length > 0 ? select.SelectedOptions[0].Value : select.Options.Length > 0 ? select.Options[0].Value : null;
                    break;
                case IHtmlTextAreaElement area when !string.IsNullOrEmpty(area.Name):
                    fields[area.Name!] = area.Value;
                    break;
            }
        }

        return fields;
    }
}
