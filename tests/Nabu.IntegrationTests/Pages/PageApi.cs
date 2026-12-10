using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Pages;

/// <summary>PAG-01 to PAG-05: the page API as the editor calls it, for tests.</summary>
internal static class PageApi
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The smallest MP4 Nabu accepts: an <c>ftyp</c> box, then a little data.</summary>
    public static byte[] Mp4 { get; } = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 2, 0, (byte)'i', (byte)'s', (byte)'o', (byte)'m', (byte)'m', (byte)'p', (byte)'4', (byte)'1', 0, 0, 0, 8, (byte)'f', (byte)'r', (byte)'e', (byte)'e'];

    public static async Task<JsonElement> CreatePageAsync(this TestBrowser browser, string? title, Guid? folderId = null, string? template = null)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Post, "/api/v1/pages", new { title, folderId, template });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    /// <summary>
    /// PAG-02 and SEC-15 (ADR 0080): GETs the stable address of a page's file (or a screenshot on a page), which must
    /// redirect, never cached, to a signed <c>/media</c> URL, and returns that URL's answer to the same browser.
    /// </summary>
    public static async Task<HttpResponseMessage> FileAsync(this TestBrowser browser, string url, Action<HttpRequestMessage>? configure = null)
    {
        var redirect = await browser.GetAsync(url);
        redirect.StatusCode.Should().Be(HttpStatusCode.Redirect, url);
        redirect.Headers.CacheControl!.NoStore.Should().BeTrue("access is checked again next time");
        var signed = TestBrowser.Location(redirect);
        signed.Should().StartWith("/media/");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(signed, UriKind.Relative));
        configure?.Invoke(request);
        return await browser.Client.SendAsync(request, Ct);
    }

    /// <summary>The signed <c>/media</c> URL the stable address of a page's file redirects to (see <see cref="FileAsync"/>).</summary>
    public static async Task<string> SignedUrlAsync(this TestBrowser browser, string url)
    {
        var redirect = await browser.GetAsync(url);
        redirect.StatusCode.Should().Be(HttpStatusCode.Redirect, url);
        return TestBrowser.Location(redirect);
    }

    public static async Task<JsonElement> GetPageAsync(this TestBrowser browser, Guid pageId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{pageId}", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    /// <summary>Adds a block after <paramref name="afterBlockId"/> (at the end when null); answers the block as stored.</summary>
    public static async Task<JsonElement> AddBlockAsync(this TestBrowser browser, Guid pageId, string kind, object? fields = null, Guid? afterBlockId = null, bool atEnd = true)
    {
        if (afterBlockId is null && atEnd)
        {
            var blocks = (await browser.GetPageAsync(pageId)).GetProperty("blocks");
            afterBlockId = blocks.GetArrayLength() == 0 ? null : blocks[blocks.GetArrayLength() - 1].GetProperty("id").GetGuid();
        }

        var body = JsonSerializer.SerializeToNode(fields ?? new { })!.AsObject();
        body["kind"] = kind;
        body["afterBlockId"] = afterBlockId?.ToString();
        var response = await browser.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{pageId}/blocks", body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("block");
    }

    /// <summary>The answer to a block command that must be refused with <paramref name="status"/>.</summary>
    public static async Task<string> RefusedAsync(this Task<HttpResponseMessage> sending, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        var response = await sending;
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(status, text);
        return text;
    }

    public static Task<HttpResponseMessage> UpdateBlockAsync(this TestBrowser browser, Guid pageId, JsonElement block, object changes)
    {
        var body = JsonSerializer.SerializeToNode(changes)!.AsObject();
        body["rowVersion"] = block.GetProperty("rowVersion").GetString();
        return browser.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{pageId}/blocks/{block.GetProperty("id").GetGuid()}", body);
    }

    public static async Task<JsonElement> UpdatedBlockAsync(this TestBrowser browser, Guid pageId, JsonElement block, object changes)
    {
        var response = await browser.UpdateBlockAsync(pageId, block, changes);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("block");
    }

    public static async Task<HttpResponseMessage> UploadAsync(this TestBrowser browser, Guid pageId, JsonElement block, byte[] content, string fileName, string contentType)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "file", fileName);
        form.Add(new StringContent(block.GetProperty("rowVersion").GetString()!), "rowVersion");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/pages/{pageId}/blocks/{block.GetProperty("id").GetGuid()}/file", UriKind.Relative)) { Content = form };
        request.Headers.Add("RequestVerificationToken", await browser.AntiforgeryTokenAsync());
        return await browser.Client.SendAsync(request, Ct);
    }

    public static async Task<JsonElement> UploadedAsync(this TestBrowser browser, Guid pageId, JsonElement block, byte[] content, string fileName, string contentType)
    {
        var response = await browser.UploadAsync(pageId, block, content, fileName, contentType);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("block");
    }

    /// <summary>The HTML of a page that must open.</summary>
    public static async Task<string> HtmlAsync(this TestBrowser browser, string url)
    {
        var response = await browser.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, url);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    public static Guid Id(this JsonElement element) => element.GetProperty("id").GetGuid();

    public static List<string> Kinds(this JsonElement page) =>
        [.. page.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("kind").GetString()!)];
}
