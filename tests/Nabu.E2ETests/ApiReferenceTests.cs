using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// EXT-01 and EXT-02 (ADR 0064) in a real browser: the API reference, reached from the token page, is drawn by Swagger
/// UI from the server's own OpenAPI document under the site's Content Security Policy, with nothing refused and nothing
/// fetched from anywhere else, and shows the calls that have a replacement as deprecated.
/// </summary>
public sealed class ApiReferenceTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task The_api_reference_is_drawn_from_the_servers_own_document()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        var elsewhere = new List<string>();
        page.Request += (_, request) =>
        {
            if (!request.Url.StartsWith(server.BaseUrl, StringComparison.Ordinal)
                && !request.Url.StartsWith("data:", StringComparison.Ordinal)
                && !request.Url.StartsWith("blob:", StringComparison.Ordinal))
            {
                elsewhere.Add(request.Url);
            }
        };
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);

        await page.GotoAsync($"{server.BaseUrl}/Account/Tokens");
        await page.Locator("#api-reference-link").ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "API reference", Level = 1 })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#swagger-ui .info .title")).ToContainTextAsync("Nabu API");
        await Assertions.Expect(page.Locator("#operations-tag-Members")).ToBeVisibleAsync();

        // The old sharing calls, marked deprecated with their replacement.
        await page.Locator("#operations-tag-Sharing").ClickAsync();
        var shares = page.Locator("#swagger-ui .opblock-deprecated").Filter(new() { Has = page.Locator("[data-path='/api/v1/guides/{guideId}/shares']") });
        await Assertions.Expect(shares).ToBeVisibleAsync();
        await shares.Locator(".opblock-summary-control").First.ClickAsync();
        await Assertions.Expect(shares).ToContainTextAsync("Deprecated since 2026-12-08: use /api/v1/guides/{guideId}/access.");
        await Browser.CaptureAsync(page, "api-reference");

        // Dark mode: Swagger UI has light colours only, so it keeps a light panel that its text can be read on.
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await page.ReloadAsync();
        await Assertions.Expect(page.Locator("html")).ToHaveAttributeAsync("data-bs-theme", "dark");
        await Assertions.Expect(page.Locator("#swagger-ui .info .title")).ToContainTextAsync("Nabu API");
        (await page.Locator("#swagger-ui").EvaluateAsync<string>("e => getComputedStyle(e).backgroundColor")).Should().Be("rgb(255, 255, 255)");
        await Browser.CaptureAsync(page, "api-reference-dark");

        _browser.ConsoleErrors.Should().BeEmpty("Swagger UI runs under the Content Security Policy");
        elsewhere.Should().BeEmpty("the reference is served by Nabu and fetches nothing from anywhere else");
    }
}
