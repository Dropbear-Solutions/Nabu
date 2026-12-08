using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Nabu.Infrastructure.Configuration;

namespace Nabu.Web.Accounts;

/// <summary>
/// SEC-19 (ADR 0039): with a certificate instead of a client secret, Nabu proves who it is when it redeems the
/// sign-in code by sending a short-lived JWT signed with the certificate's private key (RFC 7523, as Entra ID
/// documents for certificate credentials): audience the token endpoint, issuer and subject the client ID, the
/// certificate's thumbprint in the header.
/// </summary>
internal static class EntraClientAssertion
{
    public const string AssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";

    /// <summary>How long an assertion is valid: long enough for the one request it is made for.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>A signed client assertion for <paramref name="tokenEndpoint"/>.</summary>
    public static string Create(X509Certificate2 certificate, string clientId, string tokenEndpoint, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var issued = now.UtcDateTime;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = clientId,
            Audience = tokenEndpoint,
            Subject = new ClaimsIdentity([new Claim(JwtRegisteredClaimNames.Sub, clientId), new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("D"))]),
            IssuedAt = issued,
            NotBefore = issued,
            Expires = issued + Lifetime,
            // X509SigningCredentials puts the certificate's thumbprint in the header (x5t), which Entra ID needs to find it.
            SigningCredentials = new X509SigningCredentials(certificate, SecurityAlgorithms.RsaSha256),
        };
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);
    }

    /// <summary>
    /// When a certificate is configured, adds a client assertion to the code redemption in place of the client secret
    /// (the OpenID Connect handler itself only knows secrets). Does nothing when another handler already redeemed the code.
    /// </summary>
    public static void Apply(AuthorizationCodeReceivedContext context, EntraCredentials credentials, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(credentials);
        if (context.HandledCodeRedemption || context.TokenEndpointRequest is null || credentials.Certificate is not { } certificate)
        {
            return;
        }

        var endpoint = context.Options.Configuration?.TokenEndpoint
            ?? throw new InvalidOperationException("The OpenID Connect metadata has no token endpoint.");
        context.TokenEndpointRequest.ClientSecret = null;
        context.TokenEndpointRequest.ClientAssertionType = AssertionType;
        context.TokenEndpointRequest.ClientAssertion = Create(certificate, context.Options.ClientId!, endpoint, time.GetUtcNow());
    }
}
