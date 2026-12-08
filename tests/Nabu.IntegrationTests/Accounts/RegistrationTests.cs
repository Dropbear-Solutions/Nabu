using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>SEC-01, SEC-02: registration is invite-only by default; self-registration confirms the email address.</summary>
public sealed class RegistrationTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Registration_is_invitation_only_by_default()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        using var visitor = new TestBrowser(factory);

        var page = await visitor.OpenAsync("/Account/Register");

        page.QuerySelector("main")!.TextContent.Should().Contain("by invitation only");
        page.QuerySelector("form input[name='Input.Email']").Should().BeNull();
        await visitor.OpenAsync("/Account/Login");
        var post = await visitor.PostAsync("/Account/Register", new Dictionary<string, string?>
        {
            ["Input.DisplayName"] = "Sneaky",
            ["Input.Email"] = "sneaky@example.com",
            ["Input.WorkspaceName"] = "Sneaky",
            ["Input.Password"] = AccountScenarios.Password,
            ["Input.ConfirmPassword"] = AccountScenarios.Password,
        });
        post.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Self_registration_creates_a_workspace_and_requires_email_confirmation()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        factory.Settings["Authentication:LocalAccounts:AllowSelfRegistration"] = "true";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        using var visitor = new TestBrowser(factory);

        await visitor.OpenAsync("/Account/Register");
        await visitor.SubmitAndFollowAsync("main form", new Dictionary<string, string?>
        {
            ["Input.DisplayName"] = "Sam Signup",
            ["Input.Email"] = "sam@example.com",
            ["Input.WorkspaceName"] = "Sam's team",
            ["Input.Password"] = AccountScenarios.Password,
            ["Input.ConfirmPassword"] = AccountScenarios.Password,
        });
        visitor.Messages().Should().Contain("Check your email");

        // Not confirmed yet: the right password gets "confirm your email", not a session.
        (await visitor.SignInAsync("sam@example.com")).StatusCode.Should().Be(HttpStatusCode.OK);
        await visitor.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = "sam@example.com", ["Input.Password"] = AccountScenarios.Password });
        visitor.Messages().Should().Contain("Confirm your email address");

        await factory.RunJobsAsync();
        await visitor.OpenAsync(EmailOutbox.LinkIn(factory.Outbox.To("sam@example.com"), "/Account/ConfirmEmail"));
        visitor.Page!.QuerySelector("h1")!.TextContent.Should().Be("Email address confirmed");

        TestBrowser.Location(await visitor.SignInAsync("sam@example.com")).Should().Be("/");
        (await visitor.OpenAsync("/")).QuerySelector("h1")!.TextContent.Should().Be("Sam's team");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        (await db.Workspaces.CountAsync(TestContext.Current.CancellationToken)).Should().Be(2);
        (await db.WorkspaceMembers.CountAsync(m => m.Role == WorkspaceRole.Owner, TestContext.Current.CancellationToken)).Should().Be(2);
    }

    [Fact]
    public async Task Registering_an_existing_address_reveals_nothing_and_emails_the_owner_of_the_address()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        factory.Settings["Authentication:LocalAccounts:AllowSelfRegistration"] = "true";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        using var visitor = new TestBrowser(factory);

        await visitor.OpenAsync("/Account/Register");
        await visitor.SubmitAndFollowAsync("main form", new Dictionary<string, string?>
        {
            ["Input.DisplayName"] = "Impostor",
            ["Input.Email"] = "owner@example.com",
            ["Input.WorkspaceName"] = "Takeover",
            ["Input.Password"] = AccountScenarios.Password,
            ["Input.ConfirmPassword"] = AccountScenarios.Password,
        });
        await factory.RunJobsAsync();

        visitor.Messages().Should().Contain("Check your email");
        factory.Outbox.To("owner@example.com").Subject.Should().Be("You already have a Nabu account");
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Workspaces.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }
}
