using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): what the settings change: off, whom to block, how many alerts, and settings that cannot work.
/// </summary>
public sealed class HoneyTrapSettingsTests(SqlServerFixture sql)
{
    private const string Scanner = "203.0.113.7";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Off_by_default_there_are_no_traps_at_all()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);

        (await owner.GetAsync("/.env")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await owner.GetAsync("/w/acme/honeytraps")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.OpenAsync("/w/acme/settings")).QuerySelector("#admin-menu")!.TextContent.Should().NotContain("Honey traps");
        using var visitor = new TestBrowser(factory);
        (await visitor.GetAsync("/robots.txt")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var login = await visitor.OpenAsync("/Account/Login");
        login.QuerySelector("input[name=Website]").Should().BeNull();
        login.QuerySelector("a[href^='/backup-archive']").Should().BeNull();
        (await factory.QueryAsync(db => db.HoneyTrapIncidents.AnyAsync(Ct))).Should().BeFalse();
        (await factory.JobsAsync(HoneyTrapFollowUpJob.JobType)).Should().BeEmpty();
    }

    [Fact]
    public async Task Switched_off_again_everyone_blocked_is_let_in_and_taken_off_Cloudflares_list()
    {
        using var cloudflare = new FakeCloudflare();
        var database = sql.NewDatabaseConnectionString();
        await using var on = new NabuAppFactory(database).WithHoneyTraps(cloudflare);
        using var owner = new TestBrowser(on);
        await owner.SetupOwnerAsync(on);
        await on.AddMemberAsync(await on.WorkspaceIdAsync("Acme"), "ada@example.com", WorkspaceRole.Editor);
        using (var scanner = on.From(Scanner))
        using (var ada = on.From("203.0.113.8"))
        {
            await scanner.GetAsync("/.env");
            await ada.SignInAsync("ada@example.com");
            await ada.GetAsync("/.env");
            await ada.SignInAsync("ada@example.com");
            (await ada.MeAsync()).Should().BeNull("she is blocked");
        }

        await on.RunJobsAsync();
        cloudflare.On(HoneyTrapApp.ListName).Should().Equal(Scanner);

        await using var off = new NabuAppFactory(database).WithHoneyTraps(cloudflare);
        off.Settings["HoneyTraps:Enabled"] = "false";
        using var again = off.From(Scanner);
        (await again.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.OK);
        using var adaAgain = off.From("203.0.113.8");
        await adaAgain.SignInAsync("ada@example.com");
        (await adaAgain.MeAsync()).Should().NotBeNull();

        await off.HousekeepAsync();
        cloudflare.On(HoneyTrapApp.ListName).Should().BeEmpty("nobody is to be blocked while honey traps are off");
        var calls = cloudflare.Requests.Count;
        await off.HousekeepAsync();
        cloudflare.Requests.Should().HaveCount(calls, "there is nothing left to do there");
    }

    [Fact]
    public async Task Both_blocks_the_account_and_the_address()
    {
        using var cloudflare = new FakeCloudflare();
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithHoneyTraps(cloudflare);
        factory.Settings["HoneyTraps:Block"] = "Both";
        factory.Settings["HoneyTraps:Alerts:To"] = "security@example.com, ada.boss@example.com";
        factory.Settings["HoneyTraps:Alerts:Prefix"] = "SECURITY ALERT -";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var userId = await factory.AddMemberAsync(await factory.WorkspaceIdAsync("Acme"), "ada@example.com", WorkspaceRole.Editor);
        using var ada = factory.From(Scanner);
        await ada.SignInAsync("ada@example.com");

        (await ada.GetAsync("/.env")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await factory.BlockOfAsync(userId)).Should().NotBeNull();
        (await factory.BlockOfAsync(Scanner)).Should().NotBeNull();
        (await ada.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var alert = (await factory.AlertsAsync("ada@example.com")).Should().ContainSingle().Subject;
        alert.Subject.Should().Be("SECURITY ALERT - Honey trap triggered by ada@example.com: account and address blocked");
        alert.TextBody.Should().Contain("\nSECURITY ALERT - Nabu at nabu.test");
        factory.Outbox.AllTo("ada.boss@example.com").Should().ContainSingle("every address in Alerts:To gets it");
        cloudflare.On(HoneyTrapApp.ListName).Should().Equal(Scanner);
    }

    [Fact]
    public async Task An_attack_from_many_addresses_floods_neither_the_inbox_nor_Cloudflare()
    {
        using var cloudflare = new FakeCloudflare();
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithHoneyTraps(cloudflare);
        factory.Settings["HoneyTraps:Alerts:MaxPerHour"] = "2";
        for (var i = 1; i <= 5; i++)
        {
            using var scanner = factory.From($"203.0.113.{i}");
            (await scanner.GetAsync("/.env")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "every one of them is blocked");
        }

        (await factory.AlertsAsync("Honey trap triggered by")).Should().HaveCount(2);
        cloudflare.On(HoneyTrapApp.ListName).Should().HaveCount(5);
        cloudflare.Requests.Count(r => r.StartsWith("PATCH", StringComparison.Ordinal)).Should().Be(1, "one call lists all of them, and the other jobs find nothing left to do");

        await factory.HousekeepAsync();
        await factory.HousekeepAsync();
        var summary = (await factory.AlertsAsync("more honey traps triggered")).Should().ContainSingle("the rest are told of once, together").Subject;
        summary.Subject.Should().Be("[ALERT] 3 more honey traps triggered");
        summary.TextBody.Should().Contain("203.0.113.3, 203.0.113.4, 203.0.113.5");
    }

    [Fact]
    public async Task The_server_refuses_to_start_with_settings_that_cannot_work_and_says_which()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["HoneyTraps:Enabled"] = "true";
        factory.Settings["HoneyTraps:NeverBlockAddresses:0"] = "the office";

        var start = () => factory.Server;

        start.Should().Throw<OptionsValidationException>().Which.Failures.Should()
            .Contain(f => f.Contains("HoneyTraps:Alerts:To")).And.Contain(f => f.Contains("HoneyTraps:NeverBlockAddresses contains 'the office'"));
    }
}
