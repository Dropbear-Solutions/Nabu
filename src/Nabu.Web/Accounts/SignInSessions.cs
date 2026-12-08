using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using OpenIddict.Server;

namespace Nabu.Web.Accounts;

/// <summary>
/// NFR-09 (ADR 0073, ASVS 7.1.1, 7.3.1, 7.3.2 and 7.5): how long a sign-in lasts, from <c>Identity:Sessions</c>.
/// The same limits apply to the sign-in cookie and to the browser extension's sign-in.
/// </summary>
public sealed class SignInSessionOptions
{
    public const string SectionName = "Identity:Sessions";

    /// <summary>
    /// A sign-in that is not used for this long ends: the sign-in cookie's sliding lifetime and the lifetime of the
    /// browser extension's refresh tokens. Default 14 days.
    /// </summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromDays(14);

    /// <summary>A sign-in ends this long after it began, however much it is used. Default 30 days.</summary>
    public TimeSpan AbsoluteLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Ending sessions, creating access tokens or API keys, adding a password, linking or unlinking a sign-in method,
    /// downloading one's data and deleting one's account need a sign-in at most this old; otherwise Nabu asks the
    /// person to sign in again first. Default 15 minutes.
    /// </summary>
    public TimeSpan ReauthenticationWindow { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>Refuses session limits that are too short to use or too long to be limits, at start-up.</summary>
internal sealed class SignInSessionOptionsValidator : IValidateOptions<SignInSessionOptions>
{
    public ValidateOptionsResult Validate(string? name, SignInSessionOptions options)
    {
        var failures = new List<string>();
        Check(failures, nameof(options.IdleTimeout), options.IdleTimeout, TimeSpan.FromMinutes(5), TimeSpan.FromDays(90));
        Check(failures, nameof(options.AbsoluteLifetime), options.AbsoluteLifetime, TimeSpan.FromMinutes(15), TimeSpan.FromDays(365));
        Check(failures, nameof(options.ReauthenticationWindow), options.ReauthenticationWindow, TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Check(List<string> failures, string setting, TimeSpan value, TimeSpan minimum, TimeSpan maximum)
    {
        if (value < minimum || value > maximum)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{SignInSessionOptions.SectionName}:{setting} is {value}; it must be between {minimum} and {maximum}."));
        }
    }
}

/// <summary>
/// When a sign-in began (for the absolute lifetime), kept in the sign-in ticket and in the extension's codes and refresh
/// tokens; and when the person last proved who they are (for the actions that need a recent sign-in), which for a
/// sign-in with a provider can be earlier: the provider's own <c>auth_time</c>.
/// </summary>
internal static class SignInTime
{
    /// <summary>The ticket property; refreshing the cookie keeps it, signing in again replaces it.</summary>
    public const string PropertyKey = ".nabu.signedin";

    /// <summary>The ticket property for when the person last authenticated; missing means when the sign-in began.</summary>
    public const string AuthenticatedKey = ".nabu.authenticated";

    /// <summary>The claim in the extension's authorization codes and refresh tokens only (never in an access token).</summary>
    public const string ClaimType = "nabu_signed_in";

    public static DateTimeOffset? Of(AuthenticationProperties? properties) =>
        properties is not null
        && properties.Items.TryGetValue(PropertyKey, out var value)
        && DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
            ? time
            : null;

    public static void Set(AuthenticationProperties properties, DateTimeOffset time)
    {
        ArgumentNullException.ThrowIfNull(properties);
        properties.Items[PropertyKey] = time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }

    /// <summary>When the person last authenticated: <see cref="AuthenticatedKey"/>, or else when the sign-in began.</summary>
    public static DateTimeOffset? AuthenticatedAt(AuthenticationProperties? properties) =>
        properties is not null
        && properties.Items.TryGetValue(AuthenticatedKey, out var value)
        && DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
            ? time
            : Of(properties);

    public static void SetAuthenticated(AuthenticationProperties properties, DateTimeOffset time)
    {
        ArgumentNullException.ThrowIfNull(properties);
        properties.Items[AuthenticatedKey] = time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }

    public static DateTimeOffset? FromClaim(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    public static string ToClaim(DateTimeOffset time) => time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
}

/// <summary>NFR-09 (ADR 0073, ASVS 7.5.1 and 7.5.2): actions that need a recent sign-in.</summary>
public sealed class RecentSignIn(IOptions<SignInSessionOptions> options, TimeProvider time)
{
    /// <summary>Whether the person authenticated within <see cref="SignInSessionOptions.ReauthenticationWindow"/>.</summary>
    public async Task<bool> IsRecentAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        return result.Succeeded
            && SignInTime.AuthenticatedAt(result.Properties) is { } authenticated
            && time.GetUtcNow() - authenticated <= options.Value.ReauthenticationWindow;
    }

    /// <summary>The sign-in page, which asks the person to sign in again and then goes back to <paramref name="returnUrl"/>.</summary>
    public static IActionResult SignInAgain(PageModel page, string? returnUrl)
    {
        ArgumentNullException.ThrowIfNull(page);
        return page.RedirectToPage("/Account/Login", new { returnUrl, reauthenticate = true });
    }
}

/// <summary>NFR-09 (ADR 0073): session limits for the sign-in cookie and the extension.</summary>
internal static class SignInSessions
{
    /// <summary>Call after the Identity cookie and the OpenID Connect server are configured: these settings replace theirs.</summary>
    public static IServiceCollection AddNabuSignInSessions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SignInSessionOptions>().Bind(configuration.GetSection(SignInSessionOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<SignInSessionOptions>, SignInSessionOptionsValidator>();
        services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
            .Configure<IOptions<SignInSessionOptions>>((cookie, sessions) => cookie.ExpireTimeSpan = sessions.Value.IdleTimeout);
        services.AddOptions<OpenIddictServerOptions>()
            .Configure<IOptions<SignInSessionOptions>>((server, sessions) => server.RefreshTokenLifetime = sessions.Value.IdleTimeout);
        services.AddSingleton<RecentSignIn>();
        return services;
    }

    /// <summary>
    /// ASVS 7.3.2: a sign-in ends <see cref="SignInSessionOptions.AbsoluteLifetime"/> after it began, however much it
    /// is used. A session from before v1.0, whose ticket has no sign-in time, counts from when it was stored.
    /// </summary>
    public static Func<CookieValidatePrincipalContext, Task> EndAfterAbsoluteLifetime(Func<CookieValidatePrincipalContext, Task> next) => async context =>
    {
        var services = context.HttpContext.RequestServices;
        var lifetime = services.GetRequiredService<IOptions<SignInSessionOptions>>().Value.AbsoluteLifetime;
        var signedIn = SignInTime.Of(context.Properties)
            ?? (context.HttpContext.Features.Get<UserSessionFeature>()?.CreatedUtc is { } created ? new DateTimeOffset(created, TimeSpan.Zero) : null);
        if (signedIn is { } began && services.GetRequiredService<TimeProvider>().GetUtcNow() - began > lifetime)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
            return;
        }

        await next(context);
    };
}

/// <summary>
/// NFR-09 (ADR 0073, ASVS 14.3.1): when someone signs out (or deletes their account), the browser is told to drop what
/// it cached and stored for Nabu, such as images of guides. Cookies other than the sign-in are left alone.
/// </summary>
internal static class ClearSiteData
{
    public const string HeaderName = "Clear-Site-Data";

    public const string Value = "\"cache\", \"storage\"";

    public static void Add(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Headers[HeaderName] = Value;
    }
}
