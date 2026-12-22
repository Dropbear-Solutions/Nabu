using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.Web.HoneyTraps;

namespace Nabu.IntegrationTests.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): running a server with honey traps: while Cloudflare does not answer, when a block's time is up, and
/// the operator's commands.
/// </summary>
public sealed class HoneyTrapOperationTests(SqlServerFixture sql)
{
    private const string Scanner = "203.0.113.7";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task While_Cloudflare_refuses_the_visitor_is_blocked_here_the_alert_says_so_and_Nabu_keeps_trying()
    {
        using var cloudflare = new FakeCloudflare { Refuses = HttpStatusCode.Forbidden };
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithHoneyTraps(cloudflare, clock);
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        using var scanner = factory.From(Scanner);
        await scanner.GetAsync("/.env");

        var alert = (await factory.AlertsAsync(Scanner)).Should().ContainSingle().Subject;
        alert.TextBody.Should().Contain("The address, at Cloudflare: Not yet. Cloudflare answered HTTP 403").And.Contain("Zero Trust: Edit").And.Contain("Nabu keeps trying.");
        (await scanner.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var state = (await owner.OpenAsync("/w/acme/honeytraps")).QuerySelector("#cloudflare-state")!.TextContent;
        state.Should().Contain("could not be brought up to date").And.Contain("HTTP 403").And.NotContain(FakeCloudflare.Token);

        // The queue gives up after about an hour; the housekeeping starts again.
        for (var i = 0; i < 10; i++)
        {
            clock.Advance(TimeSpan.FromHours(1.5));
            await factory.RunJobsAsync();
        }

        (await factory.JobsAsync(HoneyTrapFollowUpJob.JobType)).Should().ContainSingle().Which.Status.Should().Be(JobStatus.Failed);
        cloudflare.Refuses = null;
        await factory.HousekeepAsync();
        cloudflare.On(HoneyTrapApp.ListName).Should().Equal(Scanner);
        (await factory.AlertsAsync(Scanner)).Should().ContainSingle("the failure is not a new incident");
        (await owner.OpenAsync("/w/acme/honeytraps")).QuerySelector("#blocked-addresses tbody tr")!.TextContent.Should().Contain("Blocked").And.NotContain("Not yet");
    }

    [Fact]
    public async Task A_blocked_address_is_let_in_when_its_time_is_up_and_old_incidents_are_forgotten()
    {
        using var cloudflare = new FakeCloudflare();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithHoneyTraps(cloudflare, clock);
        factory.Settings["HoneyTraps:AddressBlockDuration"] = "1.00:00:00";
        factory.Settings["HoneyTraps:RetentionDays"] = "30";
        using var scanner = factory.From(Scanner);
        await scanner.GetAsync("/.env");
        await factory.RunJobsAsync();

        clock.Advance(TimeSpan.FromHours(23));
        (await scanner.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        clock.Advance(TimeSpan.FromHours(2));
        (await scanner.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Caught again before the housekeeping came by, then again let in.
        (await scanner.GetAsync("/.env")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await factory.IncidentsAsync(Scanner)).Should().HaveCount(2);
        clock.Advance(TimeSpan.FromHours(25));
        await factory.HousekeepAsync();
        (await factory.BlockOfAsync(Scanner)).Should().BeNull();
        cloudflare.On(HoneyTrapApp.ListName).Should().BeEmpty();
        (await factory.IncidentsAsync(Scanner)).Should().HaveCount(2, "what happened is kept longer");

        clock.Advance(TimeSpan.FromDays(31));
        await factory.HousekeepAsync();
        (await factory.IncidentsAsync(Scanner)).Should().BeEmpty();
    }

    /// <summary>Someone with a large IPv6 network has more addresses than any server wants to keep a list of.</summary>
    [Fact]
    public async Task Only_the_latest_addresses_stay_blocked()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithHoneyTraps();
        _ = factory.Server;
        await GuideData.ExecuteAsync(factory, db => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO [AccessBlocks] ([Id], [Network], [Trap], [IncidentId], [CreatedUtc])
            SELECT NEWID(), CONCAT('10.', n / 65536, '.', n / 256 % 256, '.', n % 256), 1, NEWID(), DATEADD(second, n, '2026-12-22')
            FROM (SELECT TOP ({BlockList.MaxAddresses + 5}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns a CROSS JOIN sys.all_columns b) AS numbers
            """,
            Ct));

        var blocks = factory.Services.GetRequiredService<BlockList>();
        await blocks.RefreshAsync(Ct);
        blocks.IsBlocked(IPAddress.Parse("10.0.0.5")).Should().BeFalse();
        blocks.IsBlocked(IPAddress.Parse("10.0.0.6")).Should().BeTrue();

        await factory.HousekeepAsync();
        (await factory.QueryAsync(db => db.AccessBlocks.CountAsync(Ct))).Should().Be(BlockList.MaxAddresses);
        (await factory.BlockOfAsync("10.0.0.5")).Should().BeNull();
        (await factory.BlockOfAsync("10.0.0.6")).Should().NotBeNull();
        (await RunAsync(factory, "unblock", "--all", "--yes")).Output.Should().StartWith("10000 let back in");
        blocks.IsBlocked(IPAddress.Parse("10.0.0.6")).Should().BeFalse();
    }

    [Fact]
    public async Task The_operator_lists_and_lets_back_in_from_the_command_line()
    {
        using var cloudflare = new FakeCloudflare();
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithHoneyTraps(cloudflare);
        using var owner = factory.From("203.0.113.8");
        await owner.SetupOwnerAsync(factory);
        (await RunAsync(factory, "list")).Should().Be((HoneyTrapCommands.Done, "Nobody is blocked."));

        // The only Owner tries the traps out while signed in, and nobody is left who could help on the web.
        using var scanner = factory.From(Scanner);
        await scanner.GetAsync("/.env");
        await owner.GetAsync("/.env");
        await factory.RunJobsAsync();
        var (listed, list) = await RunAsync(factory, "list");
        listed.Should().Be(HoneyTrapCommands.Done);
        list.Should().Contain("owner@example.com  since").And.Contain($"{Scanner}  since").And.Contain("also at Cloudflare");

        (await RunAsync(factory, "unblock", "Owner@Example.com")).Should().Be((HoneyTrapCommands.Done, "owner@example.com is let back in; the running server follows within seconds."));
        (await owner.SignInAsync("owner@example.com")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await RunAsync(factory, "unblock", "owner@example.com")).Code.Should().Be(HoneyTrapCommands.NotFound);

        (await RunAsync(factory, "unblock", "--all")).Code.Should().Be(HoneyTrapCommands.Usage, "without --yes");
        (await RunAsync(factory, "unblock", "--all", "--yes")).Should().Be((HoneyTrapCommands.Done, "1 let back in; the running server follows within seconds."));
        (await scanner.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.OK);
        await factory.RunJobsAsync();
        cloudflare.On(HoneyTrapApp.ListName).Should().BeEmpty();
        (await RunAsync(factory)).Code.Should().Be(HoneyTrapCommands.Usage);
        (await RunAsync(factory, "nonsense")).Code.Should().Be(HoneyTrapCommands.Usage);
    }

    [Fact]
    public async Task The_running_server_follows_what_another_process_did()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithHoneyTraps();
        using var scanner = factory.From(Scanner);
        await scanner.GetAsync("/.env");

        await GuideData.ExecuteAsync(factory, db => db.AccessBlocks.ExecuteDeleteAsync(Ct));
        (await scanner.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "it is kept in memory");
        await factory.Services.GetRequiredService<BlockList>().RefreshAsync(Ct);
        (await scanner.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);

        // And a server that starts knows from its first request.
        await scanner.GetAsync("/.env");
        await using var restarted = new NabuAppFactory(factory.ConnectionString).WithHoneyTraps();
        using var again = restarted.From(Scanner);
        (await again.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_operators_test_sends_an_alert_and_checks_Cloudflare_without_blocking_anybody()
    {
        using var cloudflare = new FakeCloudflare();
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithHoneyTraps(cloudflare);

        var (code, output) = await RunAsync(factory, "test");
        code.Should().Be(HoneyTrapCommands.Done);
        output.Should().Contain($"Cloudflare: The Zero Trust list \"{HoneyTrapApp.ListName}\" can be changed").And.Contain(HoneyTrapApp.Security);
        cloudflare.Lists.Should().ContainSingle("it makes the list, to choose in the Access policy");
        var alert = (await factory.AlertsAsync("This is a test")).Should().ContainSingle().Subject;
        alert.Subject.Should().Be("[ALERT] Test of the honey trap alerts");

        cloudflare.Refuses = HttpStatusCode.Forbidden;
        (code, output) = await RunAsync(factory, "test");
        code.Should().Be(HoneyTrapCommands.Failed);
        output.Should().Contain("Cloudflare answered HTTP 403").And.NotContain(FakeCloudflare.Token);
        (await factory.QueryAsync(db => db.AccessBlocks.AnyAsync(Ct))).Should().BeFalse();
    }

    [Fact]
    public async Task A_new_token_can_be_planted_as_it_is()
    {
        var output = new StringWriter();
        await using var services = new ServiceCollection().BuildServiceProvider();

        (await HoneyTrapCommands.RunAsync(services, ["new-token"], output)).Should().Be(HoneyTrapCommands.Done);

        ApiTokenSecret.TryParse(output.ToString().Split('\n')[0].Trim()).Should().NotBeNull();
    }

    private static async Task<(int Code, string Output)> RunAsync(NabuAppFactory factory, params string[] arguments)
    {
        var output = new StringWriter();
        var code = await HoneyTrapCommands.RunAsync(factory.Services, arguments, output);
        return (code, output.ToString().Trim());
    }
}
