using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Guides;
using Nabu.Web.Recordings;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Accounts;

/// <summary>SEC-01, SEC-02, SEC-11: ASP.NET Identity with cookie sign-in, lockout and Nabu's authorisation policies.</summary>
internal static class AccountSetup
{
    public const string ApplicationCookieName = "__Host-nabu";
    public const string ExternalCookieName = "__Host-nabu-ext";
    public const string TwoFactorCookieName = "__Host-nabu-2fa";
    public const string TwoFactorRememberCookieName = "__Host-nabu-2fa-remember";
    public const string TempDataCookieName = "__Host-nabu-td";

    /// <summary>
    /// NFR-09 (ADR 0073, ASVS 3.3.1): the OpenID Connect handlers' short-lived correlation and nonce cookies live on the
    /// callback path, so they cannot be __Host- cookies; they get the __Secure- prefix (the handlers add a suffix).
    /// </summary>
    public const string CorrelationCookiePrefix = "__Secure-nabu-oidc-c.";
    public const string NonceCookiePrefix = "__Secure-nabu-oidc-n.";

    /// <summary>Gives an OpenID Connect handler's correlation and nonce cookies Nabu's prefixed names.</summary>
    public static void NameProviderCookies(Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.CorrelationCookie.Name = CorrelationCookiePrefix;
        options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
        options.NonceCookie.Name = NonceCookiePrefix;
        options.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;
    }

    public static IServiceCollection AddNabuAccounts(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        // The default scheme is OpenIdServer.PolicyScheme: the Identity cookie, or a bearer token on /api (SEC-09).
        services.AddAuthentication().AddIdentityCookies();
        services.AddIdentityCore<NabuUser>(options =>
            {
                options.User.RequireUniqueEmail = true;
                options.User.AllowedUserNameCharacters = string.Empty; // the user name is the (validated) email address
                options.SignIn.RequireConfirmedEmail = true;
                IdentityStore.Configure(options.Stores);

                // SEC-03 (ADR 0036): authenticator codes are checked by Nabu's provider, which accepts each code once.
                options.Tokens.AuthenticatorTokenProvider = NabuAuthenticatorTokenProvider.ProviderName;
            })
            .AddSignInManager<NabuSignInManager>()
            .AddEntityFrameworkStores<NabuDbContext>()
            .AddUserStore<NabuUserStore>()
            .AddDefaultTokenProviders()
            .AddTokenProvider<NabuAuthenticatorTokenProvider>(NabuAuthenticatorTokenProvider.ProviderName)
            .AddPasswordValidator<GuessablePasswordValidator>() // NFR-09 (ADR 0073)
            .AddPasswordValidator<BreachedPasswordValidator>() // NFR-09 (Q14): off unless the operator turns it on
            .AddClaimsPrincipalFactory<NabuClaimsPrincipalFactory>()
            .AddErrorDescriber<Localization.LocalizedIdentityErrorDescriber>();

        services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.Name = ApplicationCookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.LoginPath = "/Account/Login";
            options.LogoutPath = "/Account/Logout";
            options.AccessDeniedPath = "/Account/AccessDenied";
            options.ExpireTimeSpan = TimeSpan.FromDays(14); // Identity:Sessions:IdleTimeout replaces it (ADR 0073)
            options.SlidingExpiration = true;

            // API callers get status codes, not redirects to the sign-in page.
            options.Events.OnRedirectToLogin = context => RedirectOrStatus(context.HttpContext, context.RedirectUri, StatusCodes.Status401Unauthorized);
            options.Events.OnRedirectToAccessDenied = context => RedirectOrStatus(context.HttpContext, context.RedirectUri, StatusCodes.Status403Forbidden);

            // USR-08 (ADR 0035): a deactivated account's cookies stop working at once. NFR-09 (ADR 0073): so does a
            // sign-in older than Identity:Sessions:AbsoluteLifetime.
            options.Events.OnValidatePrincipal = DeactivatedAccounts.RejectDeactivated(SignInSessions.EndAfterAbsoluteLifetime(options.Events.OnValidatePrincipal));
        });
        services.ConfigureExternalCookie(options =>
        {
            options.Cookie.Name = ExternalCookieName;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });

        // SEC-03 (ADR 0036): the cookie that carries a half-finished sign-in to the code page, and the one that lets a
        // browser skip the code, are as strict as the sign-in cookie. The second lasts as long as a sign-in (14 days)
        // and stops working when the password or two-factor settings change (the security stamp).
        services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme, options =>
        {
            options.Cookie.Name = TwoFactorCookieName;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });
        services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorRememberMeScheme, options =>
        {
            options.Cookie.Name = TwoFactorRememberCookieName;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });

        // NFR-09 (ADR 0073, ASVS 3.3.1 and 3.3.3): the cookie that carries a message to the next page is a __Host- cookie too.
        services.Configure<Microsoft.AspNetCore.Mvc.CookieTempDataProviderOptions>(options =>
        {
            options.Cookie.Name = TempDataCookieName;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });

        // Password changes and removed accounts sign other sessions out within five minutes.
        services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.FromMinutes(5));
        services.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = TimeSpan.FromHours(3));

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(Policies.WorkspaceMember, policy => policy.RequireAuthenticatedUser().AddRequirements(new WorkspaceRoleRequirement(WorkspaceRole.Guest)))
            .AddPolicy(Policies.LibraryReader, policy => policy.RequireAuthenticatedUser().AddRequirements(new WorkspaceRoleRequirement(WorkspaceRole.Viewer)))
            .AddPolicy(Policies.WorkspaceEditor, policy => policy.RequireAuthenticatedUser().AddRequirements(new WorkspaceRoleRequirement(WorkspaceRole.Editor)))
            .AddPolicy(Policies.WorkspaceAdmin, policy => policy.RequireAuthenticatedUser().AddRequirements(new WorkspaceRoleRequirement(WorkspaceRole.Admin)))
            .AddPolicy(Policies.GuideView, policy => policy.RequireAuthenticatedUser().AddRequirements(new GuidePermissionRequirement(AccessLevel.View)))
            .AddPolicy(Policies.GuideComment, policy => policy.RequireAuthenticatedUser().AddRequirements(new GuidePermissionRequirement(AccessLevel.Comment)))
            .AddPolicy(Policies.GuideEdit, policy => policy.RequireAuthenticatedUser().AddRequirements(new GuidePermissionRequirement(AccessLevel.Edit)))
            .AddPolicy(Policies.GuideManage, policy => policy.RequireAuthenticatedUser().AddRequirements(new GuidePermissionRequirement(AccessLevel.Manage)))
            .AddPolicy(Policies.PageView, policy => policy.RequireAuthenticatedUser().AddRequirements(new PagePermissionRequirement(AccessLevel.View)))
            .AddPolicy(Policies.PageComment, policy => policy.RequireAuthenticatedUser().AddRequirements(new PagePermissionRequirement(AccessLevel.Comment)))
            .AddPolicy(Policies.PageEdit, policy => policy.RequireAuthenticatedUser().AddRequirements(new PagePermissionRequirement(AccessLevel.Edit)))
            .AddPolicy(Policies.PageManage, policy => policy.RequireAuthenticatedUser().AddRequirements(new PagePermissionRequirement(AccessLevel.Manage)))
            .AddPolicy(Policies.RecordingOwner, policy => policy.RequireAuthenticatedUser().AddRequirements(new RecordingOwnerRequirement()));
        services.AddScoped<IAuthorizationHandler, WorkspaceRoleHandler>();
        services.AddScoped<IAuthorizationHandler, GuidePermissionHandler>();
        services.AddScoped<IAuthorizationHandler, PagePermissionHandler>();
        services.AddScoped<IAuthorizationHandler, RecordingOwnerHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, GuideAuthorizationResultHandler>();

        services.AddScoped<CurrentWorkspace>();
        services.AddScoped<AccountService>();
        services.AddScoped<TwoFactorService>();
        services.AddSingleton<SetupCodeService>();

        return services;
    }

    private static Task RedirectOrStatus(HttpContext context, string redirectUri, int statusCode)
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = statusCode;
        }
        else
        {
            context.Response.Redirect(redirectUri);
        }

        return Task.CompletedTask;
    }
}
