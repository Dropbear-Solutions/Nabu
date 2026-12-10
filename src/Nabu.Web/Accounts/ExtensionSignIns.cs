using Nabu.Infrastructure.OpenId;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Nabu.Web.Accounts;

/// <summary>SEC-12: a sign-in of the browser extension, as the person's list of signed-in devices shows it.</summary>
/// <param name="Id">The OpenIddict authorization's ID.</param>
/// <param name="SignedInUtc">When the extension first signed in with it.</param>
/// <param name="LastUsedUtc">When it last got tokens (they are refreshed while it is in use).</param>
/// <param name="Desktop">DSK-06 (ADR 0068): a sign-in of the Windows desktop recorder rather than the browser extension.</param>
/// <param name="UserAgent">The browser the sign-in came from, or null for one from before v1.0.</param>
/// <param name="Address">The client address the sign-in came from, or null for one from before v1.0.</param>
public sealed record ExtensionSignIn(Guid Id, DateTime? SignedInUtc, DateTime? LastUsedUtc, bool Desktop = false, string? UserAgent = null, string? Address = null);

/// <summary>
/// SEC-12 (ADR 0038): the person's signed-in browser extensions are the valid OpenIddict authorizations of the
/// extension client for them (SEC-09, ADR 0010) that still hold a token in date: one per sign-in, with the browser and
/// address it came from. Signing one out revokes the authorization and its tokens; access tokens stop at their next use,
/// because the API checks the authorization on every request. Only the person's own authorizations of the extension are
/// listed or signed out; any other ID is "not found". The Windows desktop recorder's sign-ins (DSK-06, ADR 0068) are
/// listed and signed out the same way.
/// </summary>
public sealed class ExtensionSignIns(
    IOpenIddictApplicationManager applications,
    IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens,
    TimeProvider time)
{
    public async Task<IReadOnlyList<ExtensionSignIn>> ListAsync(Guid userId, CancellationToken cancellationToken)
    {
        var signIns = new List<ExtensionSignIn>();
        foreach (var (clientId, desktop) in Clients)
        {
            if (await ApplicationIdAsync(clientId, cancellationToken) is { } applicationId)
            {
                await AddAsync(signIns, userId, applicationId, desktop, cancellationToken);
            }
        }

        return [.. signIns.OrderByDescending(s => s.LastUsedUtc ?? s.SignedInUtc)];
    }

    /// <summary>The first-party clients whose sign-ins are listed: the browser extension and the desktop recorder.</summary>
    private static readonly (string ClientId, bool Desktop)[] Clients = [(OpenIdServer.ExtensionClientId, false), (OpenIdServer.DesktopClientId, true)];

    private async Task AddAsync(List<ExtensionSignIn> signIns, Guid userId, string applicationId, bool desktop, CancellationToken cancellationToken)
    {
        await foreach (var authorization in authorizations.FindAsync(userId.ToString(), applicationId, Statuses.Valid, type: null, scopes: null, cancellationToken))
        {
            var id = await authorizations.GetIdAsync(authorization, cancellationToken);
            if (!Guid.TryParse(id, out var authorizationId))
            {
                continue;
            }

            DateTimeOffset? lastUsed = null;
            var active = false;
            var now = time.GetUtcNow();
            await foreach (var token in tokens.FindByAuthorizationIdAsync(id!, cancellationToken))
            {
                if (await tokens.GetCreationDateAsync(token, cancellationToken) is { } created && (lastUsed is null || created > lastUsed))
                {
                    lastUsed = created;
                }

                // A sign-in whose tokens have all expired, been used up or revoked can get no more: it is over.
                active |= await tokens.HasStatusAsync(token, Statuses.Valid, cancellationToken)
                    && (await tokens.GetExpirationDateAsync(token, cancellationToken) is not { } expires || expires > now);
            }

            if (!active)
            {
                continue;
            }

            var signedIn = await authorizations.GetCreationDateAsync(authorization, cancellationToken);
            var properties = await authorizations.GetPropertiesAsync(authorization, cancellationToken);
            signIns.Add(new ExtensionSignIn(
                authorizationId,
                signedIn?.UtcDateTime,
                lastUsed?.UtcDateTime,
                desktop,
                SignInDevice.Read(properties, SignInDevice.UserAgentProperty),
                SignInDevice.Read(properties, SignInDevice.AddressProperty)));
        }
    }

    /// <summary>Revokes one of the person's extension sign-ins and its tokens. False when they have none with that ID.</summary>
    public async Task<bool> SignOutAsync(Guid userId, Guid authorizationId, CancellationToken cancellationToken)
    {
        var id = authorizationId.ToString();
        var authorization = await authorizations.FindByIdAsync(id, cancellationToken);
        if (authorization is null
            || !string.Equals(await authorizations.GetSubjectAsync(authorization, cancellationToken), userId.ToString(), StringComparison.OrdinalIgnoreCase)
            || !await IsFirstPartyAsync(await authorizations.GetApplicationIdAsync(authorization, cancellationToken), cancellationToken)
            || !await authorizations.HasStatusAsync(authorization, Statuses.Valid, cancellationToken))
        {
            return false;
        }

        await authorizations.TryRevokeAsync(authorization, cancellationToken);
        await tokens.RevokeByAuthorizationIdAsync(id, cancellationToken);
        return true;
    }

    private async Task<bool> IsFirstPartyAsync(string? applicationId, CancellationToken cancellationToken)
    {
        foreach (var (clientId, _) in Clients)
        {
            if (applicationId is not null && string.Equals(await ApplicationIdAsync(clientId, cancellationToken), applicationId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<string?> ApplicationIdAsync(string clientId, CancellationToken cancellationToken) =>
        await applications.FindByClientIdAsync(clientId, cancellationToken) is { } application
            ? await applications.GetIdAsync(application, cancellationToken)
            : null;
}
