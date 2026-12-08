using System.Net;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>Steps shared by account and workspace tests, driven through the real pages.</summary>
public static class AccountScenarios
{
    /// <summary>Meets the default policy: 12+ characters, 4 different ones, and not easy to guess (ADR 0073).</summary>
    public const string Password = "Correct-Horse-42";

    /// <summary>Creates the first account through /Setup with the code from the server log; the browser ends signed in.</summary>
    public static async Task SetupOwnerAsync(this TestBrowser browser, NabuAppFactory factory, string email = "owner@example.com", string workspace = "Acme")
    {
        await browser.OpenAsync("/Setup");
        var response = await browser.SubmitAsync("main form", new Dictionary<string, string?>
        {
            ["Input.SetupCode"] = factory.SetupCode(),
            ["Input.WorkspaceName"] = workspace,
            ["Input.DisplayName"] = "Olive Owner",
            ["Input.Email"] = email,
            ["Input.Password"] = Password,
            ["Input.ConfirmPassword"] = Password,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        TestBrowser.Location(response).Should().Be("/");
    }

    public static async Task<HttpResponseMessage> SignInAsync(this TestBrowser browser, string email, string password = Password)
    {
        await browser.OpenAsync("/Account/Login");
        return await browser.SubmitAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = email, ["Input.Password"] = password });
    }

    /// <summary>Invites <paramref name="email"/> from the members page, delivers the email and returns the accept link.</summary>
    public static async Task<string> InviteAsync(this TestBrowser admin, NabuAppFactory factory, string email, WorkspaceRole role)
    {
        await admin.OpenAsync("/Workspace/Members");
        var response = await admin.SubmitAsync("form[action*='handler=Invite']", new Dictionary<string, string?>
        {
            ["Invite.Email"] = email,
            ["Invite.Role"] = role.ToString(),
        });
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        await factory.RunJobsAsync();
        return EmailOutbox.LinkIn(factory.Outbox.AllTo(email)[^1], "/Invitations/Accept");
    }

    /// <summary>Opens an invitation link in a new browser and creates the account; returns that signed-in browser.</summary>
    public static async Task<TestBrowser> AcceptAsNewUserAsync(this NabuAppFactory factory, string link, string name)
    {
        var browser = new TestBrowser(factory);
        await browser.OpenAsync(link);
        var response = await browser.SubmitAsync("form[action*='handler=Register']", new Dictionary<string, string?>
        {
            ["Input.DisplayName"] = name,
            ["Input.Password"] = Password,
            ["Input.ConfirmPassword"] = Password,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        return browser;
    }

    /// <summary>Invites and signs up a new member; returns their signed-in browser.</summary>
    public static async Task<TestBrowser> AddMemberAsync(this TestBrowser admin, NabuAppFactory factory, string email, WorkspaceRole role, string? name = null)
    {
        var link = await admin.InviteAsync(factory, email, role);
        return await factory.AcceptAsNewUserAsync(link, name ?? email.Split('@')[0]);
    }
}

/// <summary>Class fixture: an application with captured email and a signed-in owner of the "Acme" workspace.</summary>
public sealed class OwnerFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public TestBrowser Owner { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory);
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}
