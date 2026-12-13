using System.Reflection;

namespace Nabu.Web.Endpoints;

/// <summary>
/// CAP-25: the extension's options page calls this anonymously to check that a URL really is a Nabu server. Clients
/// also read which API it speaks: <c>apiVersion</c> is the major version in the address (<c>/api/v1</c>), and
/// <c>apiMinorVersion</c> counts what was added to it since v0.1, which servers before it do not send (read: 0).
/// <c>desktopRecorder</c> says whether the server takes recordings from the Windows desktop recorder (DSK-06, ADR 0068),
/// so the recorder can say so before the person signs in.
/// </summary>
internal static class ServerInfoEndpoints
{
    /// <summary>The major API version: the <c>/api/v1</c> in every address.</summary>
    public const int ApiVersion = 1;

    /// <summary>
    /// EXT-02 (ADR 0064): 1: recording API v1.1 (ADR 0045): client step ids, explicit order, chunked screenshots,
    /// sources. 2: the recording policy, <c>GET /recordings/policy</c> (ADR 0047), and the person's colour mode in
    /// <c>GET /me</c> (ADR 0049). 3: v1.0's additions: pages, versions, reviews, analytics, Word and HTML exports, link
    /// passwords, expiry and embeds, the members, invitations and teams of a workspace, and webhooks. 4: the Windows
    /// desktop recorder (ADR 0068): <c>source: desktop</c>, the desktop fields
    /// and events of event format 2, a step's <c>usedApp</c> action, <c>controlNames</c> in the recording policy and the
    /// <c>ControlName</c> rule kind; and pages as guides (ADR 0074): the page scopes, and tags, favourites, moving,
    /// access, bulk actions and paging for pages. 5: versions saved without a name and the comparison of page versions
    /// (EDT-12, ADR 0057 and ADR 0074 amended), the undo of a step's screenshot (<c>imageUndo</c> and
    /// <c>image/restore</c>, ADR 0056 amended), <c>suggestedCrop</c> in a step's view (GEN-05, ADR 0033 amended),
    /// <c>viewerModes</c> in a guide's analytics and cursors for the library (ADR 0080). 6: the trash
    /// (<c>/trash</c>) and a deleted guide's trash entry with <c>Prefer: return=representation</c> (LIB-08, ADR 0084).
    /// </summary>
    public const int ApiMinorVersion = 6;

    public static RouteGroupBuilder MapServerInfoEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/server-info", () => TypedResults.Ok(new ServerInfo("Nabu", AppVersion.Current, ApiVersion, ApiMinorVersion)
            {
                DesktopRecorder = true,
            }))
            .WithTags("Server")
            .AllowAnonymous()
            .AllowAnyApiScope()
            .WithName("GetServerInfo")
            .WithSummary("Identifies the server as Nabu and returns its version, its API version (major and minor), and whether it takes recordings from the Windows desktop recorder.");
        return api;
    }
}

internal sealed record ServerInfo(string Product, string Version, int ApiVersion, int ApiMinorVersion)
{
    /// <summary>
    /// DSK-06 (ADR 0068): the server takes recordings from the Windows desktop recorder. Always true from v1.0; a v1.0
    /// pre-release could answer false (while <c>Features:DesktopUpload</c> was off), so the recorder still reads it.
    /// </summary>
    public bool DesktopRecorder { get; init; }
}

internal static class AppVersion
{
    public static string Current { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";
}
