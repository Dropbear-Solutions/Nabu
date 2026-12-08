using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// LIB-03, USR-06, SEC-15: Company (open) &gt; Board (Restricted) in Acme. Someone from another workspace, and a member
/// who cannot see Board, get 404 for every folder route (its access routes included), through the browser and the API,
/// and nothing changes. Every route with a <c>{folderId}</c> must be listed in the tests' route list.
/// </summary>
public sealed class FolderIdorFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Olive = "owner@example.com";
    public const string Nia = "nia@example.com";
    public const string Mallory = "mallory@globex.example";

    private readonly Dictionary<string, TestBrowser> _browsers = [];

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public Folder Company { get; private set; } = null!;

    public Folder Board { get; private set; } = null!;

    /// <summary>Nia, whom the access routes try to give Board to.</summary>
    public Guid NiaId { get; private set; }

    /// <summary>A team of Acme with Nia in it (USR-05), which the access routes try to give Board to.</summary>
    public Guid TeamId { get; private set; }

    public TestBrowser Browser(string email) => _browsers[email];

    public async Task<HttpClient> BearerAsync(string email) => Factory.BearerClient(await Factory.AccessTokenAsync(Browser(email)));

    public async ValueTask InitializeAsync()
    {
        Factory.AllowExtension();
        var owner = new TestBrowser(Factory);
        await owner.SetupOwnerAsync(Factory, Olive, "Acme");
        _browsers[Olive] = owner;
        _browsers[Nia] = await owner.AddMemberAsync(Factory, Nia, WorkspaceRole.Editor);
        await Factory.CreateOwnerOfNewWorkspaceAsync(Mallory, "Globex");
        var mallory = new TestBrowser(Factory);
        await mallory.SignInAsync(Mallory);
        _browsers[Mallory] = mallory;

        var acme = await Factory.WorkspaceIdAsync("Acme");
        var oliveId = await Factory.UserIdAsync(Olive);
        Company = await Factory.CreateFolderAsync(acme, oliveId, "Company");
        Board = await Factory.CreateFolderAsync(acme, oliveId, "Board", Company, restricted: true);
        NiaId = await Factory.UserIdAsync(Nia);
        var team = new Team { WorkspaceId = acme, Name = "Everyone", CreatedUtc = DateTime.UtcNow, CreatedByUserId = oliveId };
        await GuideData.ExecuteAsync(Factory, db =>
        {
            db.Teams.Add(team);
            db.TeamMembers.Add(new TeamMember { TeamId = team.Id, UserId = NiaId, AddedUtc = DateTime.UtcNow });
            return Task.CompletedTask;
        });
        TeamId = team.Id;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        await Factory.DisposeAsync();
    }
}

public sealed class FolderIdorTests(FolderIdorFixture app) : IClassFixture<FolderIdorFixture>
{
    /// <summary>Every folder route, with a request body a legitimate caller could send.</summary>
    private static readonly Dictionary<string, Func<object?>> RouteBodies = new()
    {
        ["PATCH /api/v1/folders/{folderId}"] = () => new { name = "Taken over", restricted = false },
        ["PUT /api/v1/folders/{folderId}/parent"] = () => new { parentId = (Guid?)null },
        ["PUT /api/v1/folders/{folderId}/approvals"] = () => new { requiredApprovals = 0 },
        ["DELETE /api/v1/folders/{folderId}"] = () => null,
        ["GET /api/v1/folders/{folderId}/access"] = () => null,
        ["GET /api/v1/folders/{folderId}/access/candidates"] = () => null,
        ["PUT /api/v1/folders/{folderId}/access/users/{userId}"] = () => new { level = "Manage" },
        ["DELETE /api/v1/folders/{folderId}/access/users/{userId}"] = () => null,
        ["PUT /api/v1/folders/{folderId}/access/teams/{teamId}"] = () => new { level = "Manage" },
        ["DELETE /api/v1/folders/{folderId}/access/teams/{teamId}"] = () => null,
    };

    public static TheoryData<string> Routes => [.. RouteBodies.Keys];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Every_route_that_takes_a_folder_id_is_covered_and_needs_a_signed_in_member()
    {
        var endpoints = app.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.Parameters.Any(p => p.Name == "folderId"))
            .ToList();

        endpoints.Should().NotBeEmpty();
        foreach (var endpoint in endpoints)
        {
            var template = "/" + endpoint.RoutePattern.RawText!.Trim('/')
                .Replace("{folderId:guid}", "{folderId}", StringComparison.Ordinal)
                .Replace("{userId:guid}", "{userId}", StringComparison.Ordinal)
                .Replace("{teamId:guid}", "{teamId}", StringComparison.Ordinal);
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
            {
                RouteBodies.Should().ContainKey($"{method} {template}", "every folder route needs a cross-workspace test");
            }

            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).Should().NotBeEmpty();
        }
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Another_workspace_gets_404_in_the_browser_and_through_the_api(string route)
    {
        (await SendAsCookieAsync(FolderIdorFixture.Mallory, route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var client = await app.BearerAsync(FolderIdorFixture.Mallory);
        (await SendAsync(client, route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertUnchangedAsync();
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_member_who_cannot_see_the_folder_gets_404(string route)
    {
        (await SendAsCookieAsync(FolderIdorFixture.Nia, route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertUnchangedAsync();
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Anonymous_callers_get_401(string route)
    {
        using var anonymous = new TestBrowser(app.Factory);
        using var request = Request(route);

        (await anonymous.Client.SendAsync(request, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Another_workspace_never_sees_the_folders_in_the_tree()
    {
        var response = await app.Browser(FolderIdorFixture.Mallory).SendJsonAsync(HttpMethod.Get, "/api/v1/folders");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.Should().NotContain(app.Company.Id.ToString()).And.NotContain(app.Board.Id.ToString());

        var nia = await app.Browser(FolderIdorFixture.Nia).SendJsonAsync(HttpMethod.Get, "/api/v1/folders");
        (await nia.Content.ReadAsStringAsync(Ct)).Should().Contain(app.Company.Id.ToString()).And.NotContain(app.Board.Id.ToString());
    }

    private async Task<HttpResponseMessage> SendAsCookieAsync(string person, string route)
    {
        var browser = app.Browser(person);
        using var request = Request(route);
        request.Headers.Add("RequestVerificationToken", await browser.AntiforgeryTokenAsync());
        return await browser.Client.SendAsync(request, Ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, string route)
    {
        using var request = Request(route);
        return await client.SendAsync(request, Ct);
    }

    private HttpRequestMessage Request(string route)
    {
        var parts = route.Split(' ', 2);
        var path = parts[1]
            .Replace("{folderId}", app.Board.Id.ToString(), StringComparison.Ordinal)
            .Replace("{userId}", app.NiaId.ToString(), StringComparison.Ordinal)
            .Replace("{teamId}", app.TeamId.ToString(), StringComparison.Ordinal);
        var request = new HttpRequestMessage(HttpMethod.Parse(parts[0]), new Uri(path, UriKind.Relative));
        if (RouteBodies[route]() is { } body)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private async Task AssertUnchangedAsync()
    {
        var board = await GuideData.QueryAsync(app.Factory, db => db.Folders.AsNoTracking().SingleAsync(f => f.Id == app.Board.Id, Ct));
        (board.Name, board.IsRestricted, board.ParentId, board.DeletedUtc).Should().Be(("Board", true, app.Company.Id, (DateTime?)null));
        board.Path.Should().Be(app.Board.Path);
        (await GuideData.QueryAsync(app.Factory, db => db.TrashEntries.AnyAsync(Ct))).Should().BeFalse();
        (await GuideData.QueryAsync(app.Factory, db => db.Grants.AnyAsync(g => g.ItemId == app.Board.Id, Ct))).Should().BeFalse("nobody here may give access to Board");
    }
}
