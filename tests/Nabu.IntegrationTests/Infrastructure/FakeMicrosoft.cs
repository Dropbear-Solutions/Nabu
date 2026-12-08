using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using AngleSharp.Html.Dom;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Web.Accounts;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>A Microsoft account as Entra ID would describe it in the ID token.</summary>
public sealed record FakeMicrosoftUser(string TenantId, string ObjectId, string? Email, string Name)
{
    public string ProviderKey => $"{TenantId}:{ObjectId}";

    /// <summary>When Microsoft says the person last authenticated (the ID token's <c>auth_time</c>), if it says.</summary>
    public DateTimeOffset? AuthTime { get; init; }

    public static FakeMicrosoftUser In(string tenantId, string? email, string? name = null) =>
        new(tenantId, Guid.NewGuid().ToString("D"), email, name ?? email?.Split('@')[0] ?? "Someone");
}

/// <summary>Who the next "Sign in with Microsoft" signs in as.</summary>
public sealed class FakeMicrosoftAccounts
{
    public FakeMicrosoftUser? Next { get; set; }

    /// <summary>The <c>prompt</c> Nabu asked Microsoft for in the last sign-in (NFR-09: "login" when signing in again).</summary>
    public string? LastPrompt { get; set; }
}

/// <summary>
/// Stands in for the OpenID Connect handler of the "Microsoft" scheme: a challenge signs straight into Identity's
/// external cookie with the claims Microsoft.Identity.Web would have produced (including the "{tid}:{oid}" name
/// identifier) and returns to the callback, so the whole Nabu side of the sign-in runs for real.
/// </summary>
public sealed class FakeMicrosoftHandler(FakeMicrosoftAccounts accounts) : IAuthenticationHandler
{
    private HttpContext _context = null!;

    public Task InitializeAsync(AuthenticationScheme scheme, HttpContext context)
    {
        _context = context;
        return Task.CompletedTask;
    }

    public Task<AuthenticateResult> AuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());

    public async Task ChallengeAsync(AuthenticationProperties? properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var user = accounts.Next ?? throw new InvalidOperationException("Set FakeMicrosoftAccounts.Next before signing in with Microsoft.");
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.ProviderKey),
            new("tid", user.TenantId),
            new("oid", user.ObjectId),
            new("name", user.Name),
        };
        if (user.Email is not null)
        {
            claims.Add(new Claim("preferred_username", user.Email));
            claims.Add(new Claim("email", user.Email));
        }

        if (user.AuthTime is { } authenticated)
        {
            claims.Add(new Claim("auth_time", authenticated.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64));
        }

        accounts.LastPrompt = properties.GetParameter<string>("prompt");

        await _context.SignInAsync(IdentityConstants.ExternalScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, MicrosoftSignIn.Scheme)), properties);
        _context.Response.Redirect(properties.RedirectUri!);
    }

    public Task ForbidAsync(AuthenticationProperties? properties)
    {
        _context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}

public static class FakeMicrosoft
{
    public const string ClientId = "11111111-2222-3333-4444-555555555555";

    /// <summary>Contoso and Fabrikam are work tenants; personal Microsoft accounts all share one tenant.</summary>
    public const string Contoso = "aaaaaaaa-0000-4000-8000-000000000001";
    public const string Fabrikam = "bbbbbbbb-0000-4000-8000-000000000002";

    /// <summary>Configures Microsoft sign-in with a test app registration, optionally swapping in the fake handler.</summary>
    public static FakeMicrosoftAccounts UseMicrosoft(this NabuAppFactory factory, bool fakeHandler = true)
    {
        ArgumentNullException.ThrowIfNull(factory);
        factory.Settings["Authentication:Microsoft:Enabled"] = "true";
        factory.Settings["Authentication:Microsoft:TenantId"] = "organizations";
        factory.Settings["Authentication:Microsoft:ClientId"] = ClientId;
        factory.Settings["Authentication:Microsoft:ClientSecret"] = "test-only-secret";

        var accounts = new FakeMicrosoftAccounts();
        if (fakeHandler)
        {
            factory.ServiceOverrides.Add(services =>
            {
                services.AddSingleton(accounts);
                services.Configure<AuthenticationOptions>(options =>
                {
                    foreach (var scheme in options.Schemes.Where(s => s.Name == MicrosoftSignIn.Scheme))
                    {
                        scheme.HandlerType = typeof(FakeMicrosoftHandler);
                    }
                });
            });
        }

        return accounts;
    }

    /// <summary>Presses "Sign in with Microsoft" on <paramref name="startPage"/> as <paramref name="user"/> and follows the redirects.</summary>
    public static async Task<IHtmlDocument> SignInWithMicrosoftAsync(this TestBrowser browser, FakeMicrosoftAccounts accounts, FakeMicrosoftUser user, string startPage = "/Account/Login")
    {
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(accounts);
        accounts.Next = user;
        await browser.OpenAsync(startPage);
        var response = await browser.SubmitAsync("#microsoft-sign-in");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        return await browser.OpenAsync(TestBrowser.Location(response));
    }

    /// <summary>The account the browser is signed in as (from <c>/api/v1/me</c>), or null when it is not signed in.</summary>
    public static async Task<Me?> MeAsync(this TestBrowser browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        var response = await browser.GetAsync("/api/v1/me");
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return null;
        }

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<Me>(TestContext.Current.CancellationToken);
    }
}

public sealed record Me(Guid Id, string DisplayName, string Email, IReadOnlyList<MeWorkspace> Workspaces);

public sealed record MeWorkspace(Guid Id, string Name, string Role);
