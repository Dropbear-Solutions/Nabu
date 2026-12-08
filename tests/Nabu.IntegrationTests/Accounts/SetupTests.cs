using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>ADR 0003, USR-02, USR-03: the first account needs the setup code from the log and becomes Owner.</summary>
public sealed class SetupTests(SqlServerFixture sql)
{
    [Fact]
    public async Task A_new_server_sends_visitors_to_setup_and_logs_a_setup_code()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        using var browser = new TestBrowser(factory);

        var home = await browser.GetAsync("/");
        TestBrowser.Location(home).Should().Be("/Setup");
        factory.SetupCode().Should().MatchRegex("^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$");
        (await browser.GetAsync("/Account/Login")).Headers.Location!.OriginalString.Should().Be("/Setup");
    }

    [Fact]
    public async Task The_wrong_setup_code_is_refused()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        using var browser = new TestBrowser(factory);

        await browser.OpenAsync("/Setup");
        await browser.SubmitAndFollowAsync("main form", new Dictionary<string, string?>
        {
            ["Input.SetupCode"] = "AAAA-BBBB-CCCC",
            ["Input.WorkspaceName"] = "Acme",
            ["Input.DisplayName"] = "Mallory",
            ["Input.Email"] = "mallory@example.com",
            ["Input.Password"] = AccountScenarios.Password,
            ["Input.ConfirmPassword"] = AccountScenarios.Password,
        });

        browser.Messages().Should().Contain("setup code is not correct");
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Users.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task The_first_account_owns_a_new_workspace_and_the_code_cannot_be_reused()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        using var owner = new TestBrowser(factory);
        var code = factory.SetupCode();

        await owner.SetupOwnerAsync(factory);

        var home = await owner.OpenAsync("/");
        home.QuerySelector("h1")!.TextContent.Should().Be("Acme");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
            var user = await db.Users.SingleAsync(TestContext.Current.CancellationToken);
            user.EmailConfirmed.Should().BeTrue();
            var member = await db.WorkspaceMembers.SingleAsync(TestContext.Current.CancellationToken);
            (member.UserId, member.Role).Should().Be((user.Id, WorkspaceRole.Owner));
        }

        // The code is retired: a second visitor cannot even reach the form.
        using var stranger = new TestBrowser(factory);
        TestBrowser.Location(await stranger.GetAsync("/Setup")).Should().Be("/Account/Login");
        var post = await stranger.Client.PostAsync(
            new Uri("/Setup", UriKind.Relative),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["Input.SetupCode"] = code }),
            TestContext.Current.CancellationToken);
        post.StatusCode.Should().Be(HttpStatusCode.BadRequest, "without an antiforgery token the post is refused");
    }
}
