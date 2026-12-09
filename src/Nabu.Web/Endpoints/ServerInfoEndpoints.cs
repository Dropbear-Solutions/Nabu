using System.Reflection;

namespace Nabu.Web.Endpoints;

/// <summary>
/// CAP-25: the extension's options page calls this anonymously to check that a URL really is a Nabu server. Clients
/// also read which API it speaks: <c>apiVersion</c> is the major version in the address (<c>/api/v1</c>), and
/// <c>apiMinorVersion</c> counts what was added to it since v0.1, which servers before it do not send (read: 0).
/// </summary>
internal static class ServerInfoEndpoints
{
    /// <summary>The major API version: the <c>/api/v1</c> in every address.</summary>
    public const int ApiVersion = 1;

    /// <summary>
    /// EXT-02 (ADR 0064): 1: recording API v1.1 (ADR 0045): client step ids, explicit order, chunked screenshots,
    /// sources. 2: the recording policy, <c>GET /recordings/policy</c> (ADR 0047), and the person's colour mode in
    /// <c>GET /me</c> (ADR 0049). 3: v1.0's additions: pages, versions, reviews, analytics, Word and HTML exports, link
    /// passwords, expiry and embeds, the members, invitations and teams of a workspace, and webhooks. 4: pages as guides
    /// (ADR 0074): the page scopes, and tags, favourites, moving, access, bulk actions and paging for pages.
    /// </summary>
    public const int ApiMinorVersion = 4;

    public static RouteGroupBuilder MapServerInfoEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/server-info", () => TypedResults.Ok(new ServerInfo("Nabu", AppVersion.Current, ApiVersion, ApiMinorVersion)))
            .WithTags("Server")
            .AllowAnonymous()
            .AllowAnyApiScope()
            .WithName("GetServerInfo")
            .WithSummary("Identifies the server as Nabu and returns its version and API version (major and minor).");
        return api;
    }
}

internal sealed record ServerInfo(string Product, string Version, int ApiVersion, int ApiMinorVersion);

internal static class AppVersion
{
    public static string Current { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";
}
