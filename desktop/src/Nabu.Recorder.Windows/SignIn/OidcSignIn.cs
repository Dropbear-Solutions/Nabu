using Duende.IdentityModel;
using Duende.IdentityModel.Client;
using Duende.IdentityModel.OidcClient;
using Duende.IdentityModel.OidcClient.Browser;
using Microsoft.Extensions.Logging;
using Nabu.Recorder.Core.Upload;
using Nabu.Recorder.Windows.Shell;

namespace Nabu.Recorder.Windows.SignIn;

/// <summary>What happened when the person tried to sign in.</summary>
public enum SignInOutcome
{
    SignedIn,
    Cancelled,
    Failed,
}

/// <summary>
/// DSK-06 (ADR 0068, RFC 8252): signs in to a Nabu server with OpenID Connect: the authorization code flow with PKCE,
/// in the person's default browser (where single sign-on and their password manager work), the answer coming back to
/// a loopback port (<see cref="LoopbackReceiver"/>). The server's public client <c>nabu-desktop</c> has no secret. The
/// refresh token is kept with DPAPI (<see cref="TokenStore"/>); access tokens only in memory. Refreshes are one at a
/// time, because the server rotates refresh tokens and a token used twice ends the session.
/// </summary>
public sealed class OidcSignIn(TokenStore store, ILoggerFactory loggers) : IAccessTokenSource, IDisposable
{
    /// <summary>How long the person has to sign in in the browser.</summary>
    public static readonly TimeSpan SignInLimit = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Uri, (string Token, DateTimeOffset Expires)> _access = [];

    /// <summary>Whether a refresh token is kept for <paramref name="server"/>.</summary>
    public bool IsSignedIn(Uri server) => store.Load(server) is not null;

    public async Task<SignInOutcome> SignInAsync(Uri server, CancellationToken cancellationToken)
    {
        using var receiver = new LoopbackReceiver();
        var client = new OidcClient(Options(server, receiver.RedirectUri.AbsoluteUri, new LoopbackBrowser(receiver)));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SignInLimit);
        LoginResult result;
        try
        {
            result = await client.LoginAsync(new LoginRequest(), limit.Token);
        }
        catch (OperationCanceledException)
        {
            return SignInOutcome.Cancelled;
        }

        if (result.IsError || string.IsNullOrEmpty(result.RefreshToken))
        {
            return result.Error is "UserCancel" or "Timeout" ? SignInOutcome.Cancelled : SignInOutcome.Failed;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            store.Save(server, result.RefreshToken);
            _access[server] = (result.AccessToken, result.AccessTokenExpiration);
        }
        finally
        {
            _gate.Release();
        }

        return SignInOutcome.SignedIn;
    }

    /// <summary>
    /// DSK-06, NFR-09 (ASVS 7.4.1): forgets the tokens for <paramref name="server"/>, then revokes the refresh token at
    /// the server's revocation endpoint (RFC 7009), which ends the session there, as the browser extension does. False
    /// when the server could not be told (offline): the tokens are forgotten all the same, the access token expires
    /// within 15 minutes, and the session can be ended on the server's Sessions page.
    /// </summary>
    public async Task<bool> SignOutAsync(Uri server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        string? refreshToken;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            refreshToken = store.Load(server);
            _access.Remove(server);
            store.Delete(server);
        }
        finally
        {
            _gate.Release();
        }

        return refreshToken is null || await RevokeAsync(server, refreshToken, cancellationToken);
    }

    public async Task<string?> GetAccessTokenAsync(Uri server, bool forceRefresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _access.TryGetValue(server, out var cached) && cached.Expires - ExpiryMargin > DateTimeOffset.UtcNow)
            {
                return cached.Token;
            }

            if (store.Load(server) is not { } refreshToken)
            {
                return null;
            }

            var client = new OidcClient(Options(server, SignInSettings.RedirectUri(0).AbsoluteUri, browser: null));
            var result = await client.RefreshTokenAsync(refreshToken, cancellationToken: cancellationToken);
            if (result.IsError)
            {
                if (result.Error is "invalid_grant" or "invalid_client" or "unauthorized_client")
                {
                    // The session ended (signed out on the server, or expired): the person signs in again.
                    _access.Remove(server);
                    store.Delete(server);
                    return null;
                }

                // The server could not be reached: the upload tries again later, still signed in.
                throw new HttpRequestException(result.Error);
            }

            if (!string.IsNullOrEmpty(result.RefreshToken))
            {
                store.Save(server, result.RefreshToken);
            }

            _access[server] = (result.AccessToken, result.AccessTokenExpiration);
            return result.AccessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>The server's revocation endpoint, from its discovery document, told to revoke the refresh token.</summary>
    private static async Task<bool> RevokeAsync(Uri server, string refreshToken, CancellationToken cancellationToken)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var discovery = await http.GetDiscoveryDocumentAsync(
                new DiscoveryDocumentRequest { Address = server.AbsoluteUri, Policy = Discovery(server) }, cancellationToken);
            if (discovery.IsError || string.IsNullOrEmpty(discovery.RevocationEndpoint))
            {
                return false;
            }

            var result = await http.RevokeTokenAsync(
                new TokenRevocationRequest
                {
                    Address = discovery.RevocationEndpoint,
                    ClientId = SignInSettings.ClientId,
                    ClientCredentialStyle = ClientCredentialStyle.PostBody,
                    Token = refreshToken,
                    TokenTypeHint = OidcConstants.TokenTypes.RefreshToken,
                },
                cancellationToken);
            return !result.IsError;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The 30 seconds ran out.
            return false;
        }
    }

    /// <summary>HTTP only for a server on this computer (testing), as SettingsMerge.ServerUri allows.</summary>
    private static DiscoveryPolicy Discovery(Uri server) => new() { RequireHttps = !server.IsLoopback };

    // NFR-09 (ASVS 10.5): with no IdentityTokenValidator, OidcClient checks nothing in the ID token (not its signature,
    // nonce, audience or expiry), and LoginResult.User is built from it unchecked. The recorder never reads it: the
    // server identifies the person from each access token. Add a validator before using any ID token claim.
    private OidcClientOptions Options(Uri server, string redirectUri, IBrowser? browser) => new()
    {
        Authority = server.AbsoluteUri,
        ClientId = SignInSettings.ClientId,
        Scope = SignInSettings.Scope,
        RedirectUri = redirectUri,
        Browser = browser,
        LoadProfile = false,
        DisablePushedAuthorization = true,
        LoggerFactory = loggers,
        Policy = new Duende.IdentityModel.OidcClient.Policy { Discovery = Discovery(server) },
    };

    /// <summary>Opens the sign-in page in the default browser and waits for the answer on the loopback port.</summary>
    private sealed class LoopbackBrowser(LoopbackReceiver receiver) : IBrowser
    {
        public async Task<BrowserResult> InvokeAsync(BrowserOptions options, CancellationToken cancellationToken = default)
        {
            SystemBrowser.Open(new Uri(options.StartUrl));
            try
            {
                var answer = await receiver.ReceiveAsync(cancellationToken);
                return new BrowserResult { ResultType = BrowserResultType.Success, Response = answer.AbsoluteUri };
            }
            catch (OperationCanceledException)
            {
                return new BrowserResult { ResultType = BrowserResultType.Timeout, Error = "Timeout" };
            }
        }
    }
}
