using System.Net;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>SEC-01, SEC-02, SEC-11: sign-in, lockout, password reset and sign-out.</summary>
public sealed class SignInTests(OwnerFixture app) : IClassFixture<OwnerFixture>
{
    [Fact]
    public async Task Members_sign_in_with_email_and_password()
    {
        using var browser = new TestBrowser(app.Factory);

        var response = await browser.SignInAsync("OWNER@example.com");

        TestBrowser.Location(response).Should().Be("/");
        (await browser.OpenAsync("/")).QuerySelector("h1")!.TextContent.Should().Be("Acme");
    }

    [Fact]
    public async Task Signed_in_callers_get_404_problem_details_for_unknown_api_routes()
    {
        var response = await app.Owner.GetAsync("/api/v1/does-not-exist");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task Wrong_passwords_and_unknown_addresses_get_the_same_message()
    {
        using var browser = new TestBrowser(app.Factory);

        var wrongPassword = await ReadMessageAsync(browser, "owner@example.com", "Wrong-Password-1");
        var unknown = await ReadMessageAsync(browser, "nobody@example.com", "Wrong-Password-1");

        wrongPassword.Should().Contain("email address or password is incorrect").And.Be(unknown);
    }

    [Fact]
    public async Task Accounts_lock_after_repeated_failures_even_for_the_right_password()
    {
        var owner = app.Owner;
        using var victim = await owner.AddMemberAsync(app.Factory, "lockme@example.com", Core.Workspaces.WorkspaceRole.Viewer);
        using var attacker = new TestBrowser(app.Factory);

        for (var i = 0; i < 5; i++)
        {
            (await attacker.SignInAsync("lockme@example.com", $"Wrong-Password-{i}")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var response = await attacker.SignInAsync("lockme@example.com");
        response.StatusCode.Should().Be(HttpStatusCode.OK, "a locked account cannot sign in");
    }

    [Fact]
    public async Task Forgotten_passwords_are_reset_by_email_and_the_link_works_once()
    {
        using var member = await app.Owner.AddMemberAsync(app.Factory, "forgetful@example.com", Core.Workspaces.WorkspaceRole.Editor);
        using var browser = new TestBrowser(app.Factory);

        await browser.OpenAsync("/Account/ForgotPassword");
        await browser.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Email"] = "forgetful@example.com" });
        browser.Messages().Should().Contain("If forgetful@example.com has an account");
        await app.Factory.RunJobsAsync();
        var link = EmailOutbox.LinkIn(app.Factory.Outbox.AllTo("forgetful@example.com")[^1], "/Account/ResetPassword");

        await browser.OpenAsync(link);
        await browser.SubmitAndFollowAsync("main form", new Dictionary<string, string?>
        {
            ["Input.Password"] = "Brand-New-Secret-7",
            ["Input.ConfirmPassword"] = "Brand-New-Secret-7",
        });
        browser.Messages().Should().Contain("Your password has been changed");

        TestBrowser.Location(await browser.SignInAsync("forgetful@example.com", "Brand-New-Secret-7")).Should().Be("/");

        // The security stamp changed, so the same link cannot be used again.
        using var again = new TestBrowser(app.Factory);
        await again.OpenAsync(link);
        await again.SubmitAndFollowAsync("main form", new Dictionary<string, string?>
        {
            ["Input.Password"] = "Another-Secret-88",
            ["Input.ConfirmPassword"] = "Another-Secret-88",
        });
        again.Messages().Should().Contain("expired or is not valid");
    }

    [Fact]
    public async Task Unknown_addresses_get_no_reset_email_but_the_same_answer()
    {
        using var browser = new TestBrowser(app.Factory);
        await browser.OpenAsync("/Account/ForgotPassword");

        await browser.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Email"] = "ghost@example.com" });
        await app.Factory.RunJobsAsync();

        browser.Messages().Should().Contain("If ghost@example.com has an account");
        app.Factory.Outbox.AllTo("ghost@example.com").Should().BeEmpty();
    }

    [Fact]
    public async Task Sign_out_needs_a_post_with_an_antiforgery_token()
    {
        using var browser = new TestBrowser(app.Factory);
        await browser.SignInAsync("owner@example.com");

        (await browser.Client.PostAsync(new Uri("/Account/Logout", UriKind.Relative), null, TestContext.Current.CancellationToken))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await browser.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK, "still signed in");

        await browser.OpenAsync("/Account/Logout");
        TestBrowser.Location(await browser.SubmitAsync("main form")).Should().Be("/Account/Login");
        TestBrowser.Location(await browser.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
    }

    [Fact]
    public async Task Pages_need_a_signed_in_user_by_default()
    {
        using var browser = new TestBrowser(app.Factory);

        foreach (var page in new[] { "/Account/Profile", "/Account/ChangePassword", "/Workspace/Members", "/Workspace/Settings" })
        {
            TestBrowser.Location(await browser.GetAsync(page)).Should().StartWith("/Account/Login?ReturnUrl=", page);
        }
    }

    private static async Task<string> ReadMessageAsync(TestBrowser browser, string email, string password)
    {
        await browser.OpenAsync("/Account/Login");
        await browser.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = email, ["Input.Password"] = password });
        return browser.Page!.QuerySelector(".alert-danger")!.TextContent.Trim();
    }
}

/// <summary>SEC-11: sign-in form posts are rate-limited per client address.</summary>
public sealed class SignInRateLimitTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Too_many_sign_in_posts_get_429()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["RateLimiting:SignInPermitLimit"] = "3";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        using var browser = new TestBrowser(factory);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            statuses.Add((await browser.SignInAsync("owner@example.com", "Wrong-Password-1")).StatusCode);
        }

        // The setup post used one of the three permits from the same address.
        statuses.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests);
        (await browser.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.OK, "viewing the page is never limited");
    }
}
