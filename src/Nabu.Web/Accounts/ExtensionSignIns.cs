using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Nabu.Web.Accounts;

/// <summary>SEC-12: a sign-in of the browser extension, as the person's list of signed-in devices shows it.</summary>
/// <param name="Id">The OpenIddict authorization's ID.</param>
/// <param name="SignedInUtc">When the extension first signed in with it.</param>
/// <param name="LastUsedUtc">When it last got tokens (they are refreshed while it is in use).</param>
public sealed record ExtensionSignIn(Guid Id, DateTime? SignedInUtc, DateTime? LastUsedUtc);

/// <summary>
/// SEC-12 (ADR 0038): the person's signed-in browser extensions are the valid OpenIddict authorizations of the
/// extension client for them (SEC-09, ADR 0010). Signing one out revokes the authorization and its tokens; access
/// tokens stop at their next use, because the API checks the authorization on every request. Only the person's own
/// authorizations of the extension are listed or signed out; any other ID is "not found".
/// </summary>
public sealed class ExtensionSignIns(
    IOpenIddictApplicationManager applications,
    IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens)
{
    public async Task<IReadOnlyList<ExtensionSignIn>> ListAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (await ExtensionIdAsync(cancellationToken) is not { } extensionId)
        {
            return [];
        }

        var signIns = new List<ExtensionSignIn>();
        await foreach (var authorization in authorizations.FindAsync(userId.ToString(), extensionId, Statuses.Valid, type: null, scopes: null, cancellationToken))
        {
            var id = await authorizations.GetIdAsync(authorization, cancellationToken);
            if (!Guid.TryParse(id, out var authorizationId))
            {
                continue;
            }

            DateTimeOffset? lastUsed = null;
            await foreach (var token in tokens.FindByAuthorizationIdAsync(id!, cancellationToken))
            {
                if (await tokens.GetCreationDateAsync(token, cancellationToken) is { } created && (lastUsed is null || created > lastUsed))
                {
                    lastUsed = created;
                }
            }

            var signedIn = await authorizations.GetCreationDateAsync(authorization, cancellationToken);
            signIns.Add(new ExtensionSignIn(authorizationId, signedIn?.UtcDateTime, lastUsed?.UtcDateTime));
        }

        return [.. signIns.OrderByDescending(s => s.LastUsedUtc ?? s.SignedInUtc)];
    }

    /// <summary>Revokes one of the person's extension sign-ins and its tokens. False when they have none with that ID.</summary>
    public async Task<bool> SignOutAsync(Guid userId, Guid authorizationId, CancellationToken cancellationToken)
    {
        var id = authorizationId.ToString();
        var authorization = await authorizations.FindByIdAsync(id, cancellationToken);
        if (authorization is null
            || await ExtensionIdAsync(cancellationToken) is not { } extensionId
            || !string.Equals(await authorizations.GetSubjectAsync(authorization, cancellationToken), userId.ToString(), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(await authorizations.GetApplicationIdAsync(authorization, cancellationToken), extensionId, StringComparison.OrdinalIgnoreCase)
            || !await authorizations.HasStatusAsync(authorization, Statuses.Valid, cancellationToken))
        {
            return false;
        }

        await authorizations.TryRevokeAsync(authorization, cancellationToken);
        await tokens.RevokeByAuthorizationIdAsync(id, cancellationToken);
        return true;
    }

    private async Task<string?> ExtensionIdAsync(CancellationToken cancellationToken) =>
        await applications.FindByClientIdAsync(OpenIdServer.ExtensionClientId, cancellationToken) is { } application
            ? await applications.GetIdAsync(application, cancellationToken)
            : null;
}
