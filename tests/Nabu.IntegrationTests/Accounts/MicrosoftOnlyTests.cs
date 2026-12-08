using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// SEC-18: with email and password accounts turned off, every password, registration, confirmation, reset and
/// two-factor page and handler answers 404 as if it did not exist, for visitors and signed-in people alike, and
/// people sign in with Microsoft.
/// </summary>
public sealed class MicrosoftOnlyTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Owner = "owner@contoso.example";

    private NabuAppFactory _factory = null!;
    private FakeMicrosoftAccounts _microsoft = null!;
    private FakeMicrosoftUser _ownerAtMicrosoft = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _microsoft = _factory.UseMicrosoft();
        _factory.Settings["Authentication:LocalAccounts:Enabled"] = "false";
        await _factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        _ownerAtMicrosoft = FakeMicrosoftUser.In(FakeMicrosoft.Contoso, Owner, "Olive Owner");
        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var owner = await users.FindByEmailAsync(Owner);
        (await users.AddLoginAsync(owner!, new UserLoginInfo("Microsoft", _ownerAtMicrosoft.ProviderKey, "Microsoft"))).Succeeded.Should().BeTrue();
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Theory]
    [InlineData("/Account/Register")]
    [InlineData("/Account/ForgotPassword")]
    [InlineData("/Account/ResetPassword?code=x&email=owner%40contoso.example")]
    [InlineData("/Account/ResendConfirmation")]
    [InlineData("/Account/ConfirmEmail?userId=00000000-0000-0000-0000-000000000001&code=x")]
    [InlineData("/Account/LoginWith2fa")]
    [InlineData("/Account/LoginWithRecoveryCode")]
    public async Task Password_pages_do_not_exist_for_visitors(string url)
    {
        using var visitor = new TestBrowser(_factory);

        (await visitor.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Posting with a valid antiforgery token does not reach the page either.
        await visitor.OpenAsync("/Account/Login");
        (await visitor.PostAsync(url, new Dictionary<string, string?> { ["Input.Email"] = Owner, ["Input.Password"] = "Passw0rd!", ["Code"] = "123456" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_sign_in_page_offers_microsoft_only()
    {
        using var visitor = new TestBrowser(_factory);
        var login = await visitor.OpenAsync("/Account/Login");

        login.QuerySelector("input[name='Input.Password']").Should().BeNull();
        login.QuerySelector("#microsoft-sign-in").Should().NotBeNull();
        (await visitor.PostAsync("/Account/Login", new Dictionary<string, string?> { ["Input.Email"] = Owner, ["Input.Password"] = AccountScenarios.Password }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Signed_in_people_have_no_password_or_two_factor_pages()
    {
        using var owner = new TestBrowser(_factory);
        await owner.SignInWithMicrosoftAsync(_microsoft, _ownerAtMicrosoft);

        var profile = await owner.OpenAsync("/Account/Profile");
        profile.QuerySelector("#password-sign-in-off").Should().NotBeNull();
        profile.QuerySelector("a[href='/Account/ChangePassword'], a[href='/Account/TwoFactor']").Should().BeNull();
        (await owner.GetAsync("/Account/ChangePassword")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.GetAsync("/Account/TwoFactor")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.PostAsync("/Account/ChangePassword?handler=Set", new Dictionary<string, string?> { ["Input.NewPassword"] = "A-new-passw0rd!", ["Input.ConfirmPassword"] = "A-new-passw0rd!" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Invitations_are_accepted_with_microsoft_and_never_with_a_new_password()
    {
        using var owner = new TestBrowser(_factory);
        await owner.SignInWithMicrosoftAsync(_microsoft, _ownerAtMicrosoft);
        var link = await owner.InviteAsync(_factory, "new@contoso.example", WorkspaceRole.Editor);

        using var invited = new TestBrowser(_factory);
        var page = await invited.OpenAsync(link);
        page.QuerySelector("form[action*='handler=Register']").Should().BeNull();
        page.QuerySelector("#microsoft-sign-in").Should().NotBeNull();
        var register = await invited.PostAsync(link + (link.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "handler=Register", new Dictionary<string, string?>
        {
            ["Input.DisplayName"] = "Someone",
            ["Input.Password"] = AccountScenarios.Password,
            ["Input.ConfirmPassword"] = AccountScenarios.Password,
        });
        register.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await MicrosoftData.UserExistsAsync(_factory, "new@contoso.example")).Should().BeFalse();
    }
}
