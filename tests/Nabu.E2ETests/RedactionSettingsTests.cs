using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Privacy;

namespace Nabu.E2ETests;

/// <summary>
/// PRV-03 and PRV-05 (ADR 0042) in a real browser: the workspace's owner opens Redaction from the navigation, turns
/// phone numbers off, adds a pattern of her own and tests what would be masked in a sample, through the API and
/// without reloading the page, with no errors in the console.
/// </summary>
public sealed class RedactionSettingsTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private Browser? _browser;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_admin_turns_phone_numbers_off_adds_a_pattern_and_tests_it()
    {
        var server = fixture.Server;
        _browser = await Browser.LaunchAsync(withExtension: false);
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);

        // ADM-01: the workspace's admin pages are in the Administration menu.
        await page.GetByRole(AriaRole.Button, new() { Name = "Administration", Exact = true }).ClickAsync();
        await page.Locator("#admin-menu").GetByRole(AriaRole.Link, new() { Name = "Redaction", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Redaction", Level = 1 })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#ocr-status")).ToContainTextAsync("Screenshots are read on this server");

        // PRV-03: phone numbers off.
        var phones = page.GetByRole(AriaRole.Switch, new() { Name = "Phone numbers", Exact = true });
        await Assertions.Expect(phones).ToBeCheckedAsync();
        await phones.UncheckAsync();
        await page.Locator("#detectors-form").GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Settings saved.");
        await Assertions.Expect(phones).Not.ToBeCheckedAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Switch, new() { Name = "Email addresses", Exact = true })).ToBeCheckedAsync();

        // PRV-05: a pattern of her own.
        await page.Locator("#new-rule-kind").SelectOptionAsync(new SelectOptionValue { Label = "Pattern" });
        await page.Locator("#new-rule-name").FillAsync("Employee numbers");
        await page.Locator("#new-rule-value").FillAsync(@"EMP-\d{5}");
        await page.GetByRole(AriaRole.Button, new() { Name = "Add rule" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Rule added.");
        await Assertions.Expect(page.Locator("#rule-list")).ToContainTextAsync("Employee numbers");
        await Assertions.Expect(page.Locator("#rule-list code")).ToHaveTextAsync(@"EMP-\d{5}");

        // The tester, through the API: the rule and the email address are found, the phone number no longer is.
        var address = page.Url;
        await page.Locator("#tester-sample").FillAsync("Badge EMP-12345, call +44 20 7946 0958 or write to anna@example.com");
        await page.Locator("#tester-form").GetByRole(AriaRole.Button, new() { Name = "Test" }).ClickAsync();
        await Assertions.Expect(page.Locator("#tester-summary")).ToHaveTextAsync("2 matches would be masked.");
        var marks = page.Locator("#tester-highlighted mark");
        await Assertions.Expect(marks).ToHaveTextAsync(new[] { "EMP-12345", "anna@example.com" });
        await Assertions.Expect(marks.First).ToHaveAttributeAsync("title", "Rule “Employee numbers”");
        await Assertions.Expect(page.Locator("#tester-masked")).ToHaveTextAsync("Badge ••••••, call +44 20 7946 0958 or write to ••••••");
        page.Url.Should().Be(address, "the script tests without reloading the page");
        await Browser.CaptureAsync(page, "redaction-settings");

        // A pattern on its own, before adding it.
        await page.Locator("#tester-pattern").FillAsync("call");
        await page.Locator("#tester-form").GetByRole(AriaRole.Button, new() { Name = "Test" }).ClickAsync();
        await Assertions.Expect(page.Locator("#tester-summary")).ToHaveTextAsync("1 match would be masked.");
        await Assertions.Expect(page.Locator("#tester-highlighted mark")).ToHaveAttributeAsync("title", "The pattern being tried");
        _browser.ConsoleErrors.Should().BeEmpty();

        // What new guides are checked with, as the recording pipeline reads it.
        var (_, workspaceId) = await TestData.MemberAsync(server, TestAccount.Owner.Email);
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var redaction = await scope.ServiceProvider.GetRequiredService<RedactionService>().ForWorkspaceAsync(workspaceId, TestContext.Current.CancellationToken);
            redaction.Mask("EMP-12345 at +44 20 7946 0958").Should().Be("•••••• at +44 20 7946 0958");
        }

        // A pattern that does not compile says why, by its field; the browser logs only the refused request.
        await page.Locator("#tester-pattern").FillAsync("(call");
        await page.Locator("#tester-form").GetByRole(AriaRole.Button, new() { Name = "Test" }).ClickAsync();
        await Assertions.Expect(page.Locator("#tester-pattern-error")).ToContainTextAsync("A ( has no closing ).");
        await Assertions.Expect(page.Locator("#tester-pattern")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("is-invalid"));
        await Assertions.Expect(page.Locator("#tester-output")).ToHaveCountAsync(0);
        _browser.ConsoleErrors.Should().OnlyContain(e => e.Contains("400", StringComparison.Ordinal));
    }
}
