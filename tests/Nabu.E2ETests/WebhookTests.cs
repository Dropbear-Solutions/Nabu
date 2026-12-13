using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// EXT-03 (ADR 0065) in a real browser: an owner adds a webhook from the Administration menu, copies its signing key
/// (shown once), sends it a test message and watches it arrive in the log, signed with that key.
/// </summary>
public sealed class WebhookTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private readonly ConcurrentQueue<(Dictionary<string, string> Headers, string Body)> _received = new();
    private Browser _browser = null!;
    private WebApplication _receiver = null!;
    private string _receiverUrl = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: false);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        _receiver = builder.Build();
        _receiver.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var headers = context.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString(), StringComparer.Ordinal);
            _received.Enqueue((headers, await reader.ReadToEndAsync(context.RequestAborted)));
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        await _receiver.StartAsync();
        _receiverUrl = _receiver.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/nabu";
    }

    public async ValueTask DisposeAsync()
    {
        await _browser.DisposeAsync();
        await _receiver.StopAsync();
        await _receiver.DisposeAsync();
    }

    [Fact]
    public async Task An_owner_adds_a_webhook_and_sees_its_test_message_delivered()
    {
        var server = fixture.Server;
        await _browser.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"], new() { Origin = server.BaseUrl });
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await page.GotoAsync($"{server.BaseUrl}/");
        await page.GetByRole(AriaRole.Button, new() { Name = "Administration", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Webhooks" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Webhooks", Level = 1 })).ToBeVisibleAsync();

        // Every event is chosen to begin with; this one only wants published guides.
        await page.GetByLabel("Name", new() { Exact = true }).FillAsync("Help desk");
        await page.GetByLabel("Address").FillAsync(_receiverUrl);
        foreach (var other in new[] { "guide.created", "guide.updated", "guide.deleted", "comment.added" })
        {
            await page.Locator($"#webhook-event-{other.Replace('.', '-')}").UncheckAsync();
        }

        await page.GetByRole(AriaRole.Button, new() { Name = "Add webhook" }).ClickAsync();
        var shown = page.GetByRole(AriaRole.Status).Filter(new() { HasText = "The signing key of “Help desk”" });
        await Assertions.Expect(shown).ToBeVisibleAsync();
        var secret = await page.GetByLabel("Signing key").InputValueAsync();
        secret.Should().StartWith("whsec_");
        // The page writes to the clipboard after the click and says whether it could. The browser refuses the write when
        // the page has lost the focus (another test's window, under load): the page then says so and the test tries again.
        var status = shown.Locator("[data-copy-status]");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await status.EvaluateAsync("e => e.textContent = ''");
            await page.BringToFrontAsync();
            await shown.GetByRole(AriaRole.Button, new() { Name = "Copy" }).ClickAsync();
            await Assertions.Expect(status).Not.ToBeEmptyAsync();
            if ((await status.TextContentAsync())!.StartsWith("Copied", StringComparison.Ordinal))
            {
                break;
            }
        }

        await Assertions.Expect(status).ToHaveTextAsync("Copied. Keep it somewhere safe.");
        var copied = string.Empty;
        for (var tries = 0; tries < 50 && copied != secret; tries++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            copied = await page.EvaluateAsync<string>("() => navigator.clipboard.readText()");
        }

        copied.Should().Be(secret);
        await Assertions.Expect(page.Locator("#webhook-list")).ToContainTextAsync("guide.published");
        await Browser.CaptureAsync(page, "webhooks");

        // Its page: a test message, delivered and signed with the key.
        await page.GetByRole(AriaRole.Link, new() { Name = "Help desk" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Help desk", Level = 1 })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Send a test message" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert")).ToContainTextAsync("A test message is on its way.");
        var delivered = page.Locator("#delivery-list [data-delivery-status='succeeded']");
        for (var tries = 0; tries < 40 && await delivered.CountAsync() == 0; tries++)
        {
            await page.WaitForTimeoutAsync(250);
            await page.GetByRole(AriaRole.Link, new() { Name = "Refresh" }).ClickAsync();
        }

        await Assertions.Expect(delivered).ToContainTextAsync("Delivered (204)");
        await page.Locator("#delivery-list summary").First.ClickAsync();
        await Assertions.Expect(page.Locator("#delivery-list .webhook-payload").First).ToContainTextAsync("\"type\": \"ping\"");
        await Browser.CaptureAsync(page, "webhook-log");

        var (headers, body) = _received.Should().ContainSingle().Which;
        var key = Convert.FromBase64String(secret["whsec_".Length..]);
        var expected = "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{headers["webhook-id"]}.{headers["webhook-timestamp"]}.{body}")));
        headers["webhook-signature"].Should().Be(expected);
        _browser.ConsoleErrors.Should().BeEmpty();
    }
}
