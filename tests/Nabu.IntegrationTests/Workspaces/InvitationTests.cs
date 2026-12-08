using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>USR-04: invitations by email with a 7-day expiry; only a hash of the token is stored.</summary>
public sealed class InvitationTests(OwnerFixture app) : IClassFixture<OwnerFixture>
{
    [Fact]
    public async Task An_invited_person_creates_an_account_and_joins_with_the_invited_role()
    {
        var link = await app.Owner.InviteAsync(app.Factory, "ed@example.com", WorkspaceRole.Editor);
        var email = app.Factory.Outbox.To("ed@example.com");
        email.Subject.Should().Be("Olive Owner invited you to Acme on Nabu");

        using var ed = await app.Factory.AcceptAsNewUserAsync(link, "Ed Editor");

        (await ed.OpenAsync("/")).QuerySelector("h1")!.TextContent.Should().Be("Acme");
        ed.Page!.QuerySelector("main")!.TextContent.Should().Contain("(Editor)");
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == "ed@example.com", TestContext.Current.CancellationToken);
        user.EmailConfirmed.Should().BeTrue("the invitation link proves the address");
        var invitation = await db.Invitations.SingleAsync(i => i.Email == "ed@example.com", TestContext.Current.CancellationToken);
        invitation.AcceptedByUserId.Should().Be(user.Id);
        invitation.TokenHash.Should().HaveCount(32);
        var token = link.Split("token=")[1];
        (await db.Invitations.AnyAsync(i => i.Email == token, TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task An_accepted_invitation_cannot_be_used_again()
    {
        var link = await app.Owner.InviteAsync(app.Factory, "once@example.com", WorkspaceRole.Viewer);
        using var first = await app.Factory.AcceptAsNewUserAsync(link, "First");
        using var second = new TestBrowser(app.Factory);

        var page = await second.OpenAsync(link);

        page.QuerySelector("h1")!.TextContent.Should().Be("This invitation is no longer valid");
        page.QuerySelector("main")!.TextContent.Should().Contain("already been accepted");
    }

    [Fact]
    public async Task Inviting_the_same_address_again_replaces_the_earlier_invitation()
    {
        var oldLink = await app.Owner.InviteAsync(app.Factory, "twice@example.com", WorkspaceRole.Viewer);
        var newLink = await app.Owner.InviteAsync(app.Factory, "twice@example.com", WorkspaceRole.Editor);
        using var browser = new TestBrowser(app.Factory);

        (await browser.OpenAsync(oldLink)).QuerySelector("main")!.TextContent.Should().Contain("withdrawn, or a newer invitation replaced it");
        (await browser.OpenAsync(newLink)).QuerySelector("main")!.TextContent.Should().Contain("as an Editor");
    }

    [Fact]
    public async Task A_withdrawn_invitation_stops_working()
    {
        var link = await app.Owner.InviteAsync(app.Factory, "withdrawn@example.com", WorkspaceRole.Viewer);
        await app.Owner.OpenAsync("/Workspace/Members");
        app.Owner.Page!.QuerySelector("main")!.TextContent.Should().Contain("withdrawn@example.com");

        var response = await app.Owner.SubmitAsync(app.Owner.FormNear("form[action*='handler=Revoke']", "withdrawn@example.com"));
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);

        using var browser = new TestBrowser(app.Factory);
        (await browser.OpenAsync(link)).QuerySelector("h1")!.TextContent.Should().Be("This invitation is no longer valid");
    }

    [Fact]
    public async Task A_signed_in_user_can_only_accept_an_invitation_sent_to_their_own_address()
    {
        using var other = await app.Owner.AddMemberAsync(app.Factory, "other@example.com", WorkspaceRole.Viewer);
        var link = await app.Owner.InviteAsync(app.Factory, "intended@example.com", WorkspaceRole.Admin);

        var page = await other.OpenAsync(link);

        page.QuerySelector(".alert-warning")!.TextContent.Should().Contain("this invitation was sent to intended@example.com");
        page.QuerySelector("form[action*='handler=Accept']").Should().BeNull();
        var token = link.Split("token=")[1];
        var forced = await other.PostAsync($"/Invitations/Accept?handler=Accept&token={token}", new Dictionary<string, string?>());
        forced.StatusCode.Should().Be(HttpStatusCode.OK, "the page re-renders with an error instead of accepting");
        await using var scope = app.Factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Invitations
            .Where(i => i.Email == "intended@example.com").Select(i => i.AcceptedUtc).SingleAsync(TestContext.Current.CancellationToken))
            .Should().BeNull();
    }

    [Fact]
    public async Task Someone_who_already_has_an_account_signs_in_to_accept()
    {
        // A former member: they have an account but are no longer in the workspace.
        using (var former = await app.Owner.AddMemberAsync(app.Factory, "returning@example.com", WorkspaceRole.Viewer))
        {
            await app.Owner.OpenAsync("/Workspace/Members");
            (await app.Owner.SubmitAsync(app.Owner.FormNear("form[action*='handler=Remove']", "returning@example.com"))).StatusCode.Should().Be(HttpStatusCode.Redirect);
        }

        var link = await app.Owner.InviteAsync(app.Factory, "returning@example.com", WorkspaceRole.Editor);
        using var browser = new TestBrowser(app.Factory);
        var page = await browser.OpenAsync(link);
        page.QuerySelector("form[action*='handler=Register']").Should().BeNull("an existing account must sign in, not register again");
        var signIn = page.QuerySelector("main a[href^='/Account/Login']")!.GetAttribute("href")!;

        await browser.OpenAsync(System.Net.WebUtility.HtmlDecode(signIn));
        var response = await browser.SubmitAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = "returning@example.com", ["Input.Password"] = AccountScenarios.Password });
        TestBrowser.Location(response).Should().StartWith("/Invitations/Accept?token=");
        await browser.OpenAsync(TestBrowser.Location(response));
        TestBrowser.Location(await browser.SubmitAsync("form[action*='handler=Accept']")).Should().Be("/");

        (await browser.OpenAsync("/")).QuerySelector("main")!.TextContent.Should().Contain("(Editor)");
    }
}

/// <summary>USR-04: the 7-day expiry, with a fake clock.</summary>
public sealed class InvitationExpiryTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Invitations_expire_after_seven_days()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(clock));
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var link = await owner.InviteAsync(factory, "late@example.com", WorkspaceRole.Viewer);
        using var browser = new TestBrowser(factory);

        clock.Advance(TimeSpan.FromDays(6.9));
        (await browser.OpenAsync(link)).QuerySelector("h1")!.TextContent.Should().Be("Join Acme");
        clock.Advance(TimeSpan.FromDays(0.2));
        var page = await browser.OpenAsync(link);

        page.QuerySelector("main")!.TextContent.Should().Contain("It has expired");
    }
}
