using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>
/// SEC-18: at least one way to sign in must be on: email and password, Microsoft (SEC-16), or another OpenID Connect
/// provider (SEC-04). Otherwise nobody could sign in, and the server refuses to start.
/// </summary>
internal sealed class SignInMethodsValidator(IOptions<MicrosoftAuthenticationOptions> microsoft, IOptions<OpenIdConnectProvidersOptions> providers) : IValidateOptions<LocalAccountOptions>
{
    public ValidateOptionsResult Validate(string? name, LocalAccountOptions options) =>
        options.Enabled || MicrosoftSignIn.IsConfigured(microsoft.Value) || providers.Value.Enabled().Any()
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                "Authentication:LocalAccounts:Enabled is false, Microsoft sign-in is not set up (Authentication:Microsoft:Enabled, TenantId "
                + "and ClientId) and no other OpenID Connect provider is (Authentication:OpenIdConnect:Providers), so nobody could sign in. "
                + "Enable local accounts or configure a sign-in provider.");
}
