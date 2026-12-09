using System.Net;
using System.Net.Http.Headers;

namespace Nabu.Recorder.Core.Upload;

/// <summary>Gives the recorder an access token, refreshing it when it has expired (DSK-06).</summary>
public interface IAccessTokenSource
{
    /// <summary>A valid access token for <paramref name="server"/>; null when the person must sign in.</summary>
    Task<string?> GetAccessTokenAsync(Uri server, bool forceRefresh, CancellationToken cancellationToken);
}

/// <summary>
/// DSK-06: adds the access token to each call. When the server refuses it (401), the token is refreshed once and the call
/// repeated; a second refusal reaches the uploader, which asks the person to sign in again.
/// </summary>
public sealed class BearerTokenHandler(IAccessTokenSource tokens, Uri server) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestUri?.AbsolutePath.EndsWith("/server-info", StringComparison.Ordinal) == true)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        var token = await tokens.GetAccessTokenAsync(server, forceRefresh: false, cancellationToken);
        if (token is null)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { RequestMessage = request };
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized || !CanRepeat(request))
        {
            return response;
        }

        var refreshed = await tokens.GetAccessTokenAsync(server, forceRefresh: true, cancellationToken);
        if (refreshed is null || refreshed == token)
        {
            return response;
        }

        response.Dispose();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshed);
        return await base.SendAsync(request, cancellationToken);
    }

    /// <summary>Requests whose content can be sent twice (the multipart and byte contents here are buffered).</summary>
    private static bool CanRepeat(HttpRequestMessage request) => request.Content is null or ByteArrayContent or MultipartContent or System.Net.Http.Json.JsonContent;
}

/// <summary>DSK-06 (ADR 0068): how the recorder signs in to a Nabu server.</summary>
public static class SignInSettings
{
    /// <summary>The server's public client for the desktop recorder, registered while <c>Features:DesktopUpload</c> is on.</summary>
    public const string ClientId = "nabu-desktop";

    /// <summary>The same scopes as the browser extension: the person's identity, refresh tokens and the API.</summary>
    public const string Scope = "openid offline_access profile email nabu.api";

    /// <summary>RFC 8252 section 7.3: the code comes back to a loopback address on a port the recorder picks.</summary>
    public static Uri RedirectUri(int port) => new($"http://127.0.0.1:{port}/");
}
