using System.Net;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Workspaces;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// SEC-11: the limits added with SEC-08 and for password resets. API calls made with one personal access token or API
/// key are limited per token (429 with Retry-After), whatever their method; an account gets at most three password
/// reset emails an hour, and asking again changes nothing visible.
/// </summary>
public sealed class AccountRateLimitTests(SqlServerFixture sql)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Calls_with_one_token_are_limited_per_token()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["RateLimiting:ApiTokenPermitLimit"] = "3";
        factory.Settings["RateLimiting:ApiTokenWindow"] = "00:10:00";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var busy = await owner.CreateTokenAsync("Busy script", ["guides:read"]);
        var other = await owner.CreateTokenAsync("Other script", ["guides:read"]);
        var key = await owner.CreateKeyAsync("acme", "Busy key", WorkspaceRole.Viewer, ["guides:read"]);

        for (var i = 0; i < 3; i++)
        {
            (await factory.ApiGetAsync(busy, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var limited = await factory.ApiGetAsync(busy, "/api/v1/me");
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull();
        limited.Headers.RetryAfter!.Delta.Should().BePositive();

        (await factory.ApiGetAsync(other, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK, "each token has its own limit");
        (await factory.ApiGetAsync(key, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK, "a key too");
        for (var i = 0; i < 5; i++)
        {
            (await owner.ApiGetAsync("/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.OK, "the sign-in cookie is not limited per token");
        }

        (await factory.ApiGetAsync(busy, "/api/v1/guides")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task An_account_gets_at_most_three_reset_emails_an_hour_and_the_page_says_the_same_every_time()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        await factory.AddMemberAsync(await factory.WorkspaceIdAsync("Acme"), "flo@example.com", WorkspaceRole.Viewer);

        var answers = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            using var browser = new TestBrowser(factory);
            await browser.OpenAsync("/Account/ForgotPassword");
            await browser.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Email"] = "flo@example.com" });
            answers.Add(browser.Messages());
        }

        await factory.RunJobsAsync();
        factory.Outbox.AllTo("flo@example.com").Should().HaveCount(3);
        answers.Distinct().Should().ContainSingle().Which.Should().Contain("If flo@example.com has an account");
        factory.Logs.AllText.Should().Contain("not sent: too many reset emails");

        // Another account is not affected.
        using var other = new TestBrowser(factory);
        await other.OpenAsync("/Account/ForgotPassword");
        await other.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Email"] = "owner@example.com" });
        await factory.RunJobsAsync();
        factory.Outbox.AllTo("owner@example.com").Should().ContainSingle(m => m.Subject.Contains("password", StringComparison.OrdinalIgnoreCase));
    }
}
