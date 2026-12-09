using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Nabu.Infrastructure.Configuration;
using Nabu.Web.Security;

namespace Nabu.Web.Accounts;

/// <summary>
/// SEC-16: "Sign in with Microsoft" through Microsoft.Identity.Web, as an external login of ASP.NET Core Identity.
/// The OpenID Connect handler signs in to Identity's external cookie; <see cref="MicrosoftAccountService"/> then
/// decides which Nabu account (if any) that Microsoft identity may use.
/// </summary>
internal static partial class MicrosoftSignIn
{
    /// <summary>The authentication scheme and the <c>AspNetUserLogins.LoginProvider</c> value.</summary>
    public const string Scheme = "Microsoft";

    public const string DisplayName = "Microsoft";

    /// <summary>Enabled and given an app registration. Enabled with empty IDs (the shipped default) hides the button.</summary>
    public static bool IsConfigured(MicrosoftAuthenticationOptions options) =>
        options is not null && options.Enabled && !string.IsNullOrWhiteSpace(options.ClientId) && !string.IsNullOrWhiteSpace(options.TenantId);

    public static IServiceCollection AddNabuMicrosoftSignIn(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MicrosoftAuthenticationOptions>, MicrosoftSignInOptionsValidator>();
        services.AddOptions<MicrosoftAuthenticationOptions>().ValidateOnStart();
        services.AddScoped<MicrosoftAccountService>();

        // The scheme exists only when configured: the handler cannot start without a client ID and tenant.
        var settings = (configuration.GetSection(MicrosoftAuthenticationOptions.SectionName).Get<MicrosoftAuthenticationOptions>() ?? new()).ResolveAliases();
        if (!IsConfigured(settings))
        {
            return services;
        }

        services.AddAuthentication().AddMicrosoftIdentityWebApp(
            options =>
            {
                options.Instance = settings.Instance;
                options.TenantId = settings.TenantId;
                options.ClientId = settings.ClientId;

                // SEC-19: with a certificate there is no secret; the code is redeemed with a signed client assertion.
                options.ClientSecret = settings.Certificate.IsSet ? null : settings.ClientSecret;
                options.CallbackPath = settings.CallbackPath;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.SaveTokens = false;
                options.Scope.Add("email");
            },
            configureCookieAuthenticationOptions: null,
            openIdConnectScheme: Scheme,
            cookieScheme: null,
            displayName: DisplayName);

        // Runs after Microsoft.Identity.Web's own configuration, keeping its event handlers.
        services.AddOptions<OpenIdConnectOptions>(Scheme).PostConfigure<IOptions<MicrosoftAuthenticationOptions>>((options, _) =>
        {
            options.SignInScheme = IdentityConstants.ExternalScheme;
            AccountSetup.NameProviderCookies(options);
            var callbackPath = options.CallbackPath.Value!;

            var redirectToIdentityProvider = options.Events.OnRedirectToIdentityProvider;
            options.Events.OnRedirectToIdentityProvider = async context =>
            {
                await redirectToIdentityProvider(context);

                // NFR-09 (ADR 0073): signing in again asks Microsoft for the password again (prompt=login).
                if (context.Properties.GetParameter<string>(OpenIdConnectParameterNames.Prompt) is { Length: > 0 } prompt)
                {
                    context.ProtocolMessage.Prompt = prompt;
                }

                // All absolute URLs come from PublicBaseUrl, never from the request's Host header (DEP-18). The
                // handler stores this value after the event and sends the same one when it redeems the code.
                context.ProtocolMessage.RedirectUri = context.HttpContext.RequestServices.GetRequiredService<IPublicUrls>().Absolute(callbackPath).AbsoluteUri;
            };

            var tokenValidated = options.Events.OnTokenValidated;
            options.Events.OnTokenValidated = async context =>
            {
                await tokenValidated(context);
                if (context.Result is not null)
                {
                    return;
                }

                // Identity's external login key is the NameIdentifier claim: make it "{tid}:{oid}", never the email.
                if (context.Principal?.Identity is ClaimsIdentity identity && MicrosoftIdentity.TryRead(context.Principal) is { } microsoft)
                {
                    foreach (var claim in identity.FindAll(ClaimTypes.NameIdentifier).ToList())
                    {
                        identity.RemoveClaim(claim);
                    }

                    identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, microsoft.ProviderKey));
                }
                else
                {
                    context.Fail("The Microsoft sign-in response had no tenant or object ID.");
                }
            };

            if (settings.Certificate.IsSet)
            {
                var codeReceived = options.Events.OnAuthorizationCodeReceived;
                options.Events.OnAuthorizationCodeReceived = async context =>
                {
                    await codeReceived(context);
                    var services = context.HttpContext.RequestServices;
                    EntraClientAssertion.Apply(context, services.GetRequiredService<EntraCredentials>(), services.GetRequiredService<TimeProvider>());
                };
            }

            options.Events.OnRemoteFailure = context =>
            {
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MicrosoftSignIn));
                LogRemoteFailure(logger, context.Failure?.Message ?? "unknown error");
                context.Response.Redirect("/Account/Login?error=microsoft");
                context.HandleResponse();
                return Task.CompletedTask;
            };
        });

        // The sign-in button posts to Nabu, which redirects to Microsoft: CSP form-action must allow that origin.
        var identityProvider = new Uri(settings.Instance).GetLeftPart(UriPartial.Authority);
        services.Configure<ContentSecurityPolicyOptions>(csp => csp.FormAction.Add(identityProvider));
        return services;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Microsoft sign-in did not complete: {Reason}")]
    private static partial void LogRemoteFailure(ILogger logger, string reason);
}

/// <summary>SEC-16: settings that would stop "Sign in with Microsoft" from working are reported at start-up.</summary>
internal sealed class MicrosoftSignInOptionsValidator : IValidateOptions<MicrosoftAuthenticationOptions>
{
    private const string Section = MicrosoftAuthenticationOptions.SectionName;

    public ValidateOptionsResult Validate(string? name, MicrosoftAuthenticationOptions options)
    {
        // SEC-19 and ADM-11: the same setting under the brief's name and Nabu's, whether or not sign-in is on (Graph email uses it too).
        var failures = new List<string>(options.AliasProblems);
        if (!MicrosoftSignIn.IsConfigured(options))
        {
            return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
        }

        if (!Guid.TryParse(options.ClientId, out _))
        {
            failures.Add($"{Section}:ClientId must be the application (client) ID of the Entra app registration (a GUID).");
        }

        failures.AddRange(CredentialFailures(options));

        if (!Guid.TryParse(options.TenantId, out _) && !MicrosoftAuthenticationOptions.IsMultiTenantAlias(options.TenantId) && !options.TenantId.Contains('.', StringComparison.Ordinal))
        {
            failures.Add($"{Section}:TenantId must be a directory (tenant) ID, a verified domain, 'organizations' or 'common'.");
        }

        if (!Uri.TryCreate(options.Instance, UriKind.Absolute, out var instance) || instance.Scheme != Uri.UriSchemeHttps)
        {
            failures.Add($"{Section}:Instance must be an absolute https URL such as https://login.microsoftonline.com/.");
        }

        if (string.IsNullOrEmpty(options.CallbackPath) || options.CallbackPath[0] != '/')
        {
            failures.Add($"{Section}:CallbackPath must start with '/' (the default is /signin-oidc).");
        }

        foreach (var tenant in options.AllowedTenantIds.Where(t => EntraTenants.Normalize(t) is null))
        {
            failures.Add($"{Section}:AllowedTenantIds contains '{tenant}', which is not a directory (tenant) ID.");
        }

        if (!options.TryGetDefaultRole(out _))
        {
            failures.Add($"{Section}:DefaultRole is '{options.DefaultRole}'; use Viewer, Editor or Admin.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>SEC-19: exactly one credential, a client secret or a certificate that loads with its private key.</summary>
    private static IEnumerable<string> CredentialFailures(MicrosoftAuthenticationOptions options)
    {
        var secret = !string.IsNullOrWhiteSpace(options.ClientSecret);
        if (secret && options.Certificate.IsSet)
        {
            yield return $"{Section}: set either the client secret (Authentication__Microsoft__ClientSecret) or a certificate ({Section}:Certificate), not both.";
            yield break;
        }

        if (!secret && !options.Certificate.IsSet)
        {
            yield return $"{Section}:ClientId is set, so sign-in needs a credential: set the environment variable Authentication__Microsoft__ClientSecret, " +
                $"or a certificate with {Section}:Certificate:Path (and Authentication__Microsoft__Certificate__Password) or {Section}:Certificate:Thumbprint. See docs/microsoft-setup.md.";
            yield break;
        }

        if (options.Certificate.IsSet)
        {
            string? problem = null;
            try
            {
                using var certificate = EntraCredentials.Load(options.Certificate);
            }
            catch (EntraCertificateException ex)
            {
                problem = ex.Message;
            }

            if (problem is not null)
            {
                yield return problem;
            }
        }
    }
}

/// <summary>The parts of a Microsoft sign-in that Nabu uses. The login key is <c>{tid}:{oid}</c>, never the email.</summary>
public sealed record MicrosoftIdentity(string TenantId, string ObjectId, string? Email, string? DisplayName)
{
    public string ProviderKey => $"{TenantId}:{ObjectId}";

    /// <summary>Reads tid, oid, email and name, accepting both the short and the mapped claim types.</summary>
    public static MicrosoftIdentity? TryRead(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return null;
        }

        var tenant = EntraTenants.Normalize(principal.GetTenantId());
        var objectId = Guid.TryParse(principal.GetObjectId(), out var oid) ? oid.ToString("D") : null;
        if (tenant is null || objectId is null)
        {
            return null;
        }

        var email = new[] { principal.FindFirstValue(ClaimTypes.Email), principal.FindFirstValue("email"), principal.FindFirstValue("preferred_username") }
            .FirstOrDefault(IsEmailAddress);
        var name = principal.FindFirstValue("name") ?? principal.FindFirstValue(ClaimTypes.Name);
        return new MicrosoftIdentity(tenant, objectId, email?.Trim(), string.IsNullOrWhiteSpace(name) ? null : name.Trim());
    }

    private static bool IsEmailAddress(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && System.Net.Mail.MailAddress.TryCreate(value.Trim(), out var address)
        && string.Equals(address.Address, value.Trim(), StringComparison.OrdinalIgnoreCase);
}
