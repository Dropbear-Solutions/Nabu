using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// LIB-09: the library's bulk-action bar offers what the person's role allows, and the people a guide can be shared
/// with in bulk are the workspace's Viewers and Editors other than the person asking; access can be changed in bulk
/// for those people and the workspace's teams.
/// </summary>
public sealed class BulkActionPageTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Olive = "owner@example.com";

    private NabuAppFactory _factory = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        await _factory.CreateOwnerOfNewWorkspaceAsync(Olive, "Acme");
        var workspace = await _factory.WorkspaceIdAsync("Acme");
        await _factory.AddMemberAsync(workspace, "ada@example.com", WorkspaceRole.Admin);
        await _factory.AddMemberAsync(workspace, "ed@example.com", WorkspaceRole.Editor);
        await _factory.AddMemberAsync(workspace, "eve@example.com", WorkspaceRole.Editor);
        await _factory.AddMemberAsync(workspace, "vi@example.com", WorkspaceRole.Viewer);
        await _factory.AddMemberAsync(workspace, "gus@example.com", WorkspaceRole.Viewer);
        await _factory.SetRoleAsync("Acme", "gus@example.com", WorkspaceRole.Guest);
        await _factory.CreateGuideAsync(Olive, "Shared report");
        var oliveId = await _factory.UserIdAsync(Olive);
        await GuideData.ExecuteAsync(_factory, db =>
        {
            db.Teams.Add(new Team { WorkspaceId = workspace, Name = "Victors", CreatedUtc = DateTime.UtcNow, CreatedByUserId = oliveId });
            db.Teams.Add(new Team { WorkspaceId = workspace, Name = "Editors' club", CreatedUtc = DateTime.UtcNow, CreatedByUserId = oliveId });
            return Task.CompletedTask;
        });
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task People_for_bulk_sharing_are_the_Editors_Viewers_and_Guests_other_than_the_person_asking()
    {
        using var ed = await SignInAsync("ed@example.com");

        // USR-07: Guests are shared with like anyone else (they see only what is shared with them).
        var all = await NamesAsync(ed, "/api/v1/share-candidates");
        all.Should().Equal("eve", "gus", "vi");
        (await NamesAsync(ed, "/api/v1/share-candidates?q=VI@EXAMPLE")).Should().Equal("vi");

        using var vi = await SignInAsync("vi@example.com");
        (await vi.SendJsonAsync(HttpMethod.Get, "/api/v1/share-candidates")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Teams_and_people_for_changing_access_in_bulk_are_the_workspace_teams_and_everyone_below_admin_but_the_person_asking()
    {
        using var ed = await SignInAsync("ed@example.com");

        var all = await CandidatesAsync(ed, "/api/v1/access-candidates");
        all.Should().Equal(("Team", "Editors' club"), ("Team", "Victors"), ("User", "eve"), ("User", "gus"), ("User", "vi"));
        (await CandidatesAsync(ed, "/api/v1/access-candidates?q=vi")).Should().Equal(("Team", "Victors"), ("User", "vi"));

        // A Viewer manages nothing, so changes no access; a Guest has no member list at all (USR-07).
        using var vi = await SignInAsync("vi@example.com");
        (await vi.SendJsonAsync(HttpMethod.Get, "/api/v1/access-candidates")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var gus = await SignInAsync("gus@example.com");
        (await gus.SendJsonAsync(HttpMethod.Get, "/api/v1/access-candidates")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_bar_offers_what_the_role_allows()
    {
        using var ed = await SignInAsync("ed@example.com");
        var page = await ed.OpenAsync("/");
        page.QuerySelector("#bulk-bar")!.HasAttribute("hidden").Should().BeTrue("nothing is selected yet");
        page.QuerySelectorAll("#bulk-bar [data-bulk-action]").Select(b => b.GetAttribute("data-bulk-action")).Should().Equal("move", "tag", "access", "export", "delete");

        using var vi = await SignInAsync("vi@example.com");
        (await vi.OpenAsync("/")).QuerySelectorAll("#bulk-bar [data-bulk-action]").Select(b => b.GetAttribute("data-bulk-action")).Should().Equal("export");
    }

    private async Task<TestBrowser> SignInAsync(string email)
    {
        var browser = new TestBrowser(_factory);
        (await browser.SignInAsync(email)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        return browser;
    }

    private static async Task<List<(string Type, string Name)>> CandidatesAsync(TestBrowser browser, string url)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, url);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray()
            .Select(p => (p.GetProperty("principalType").GetString()!, p.GetProperty("name").GetString()!))];
    }

    private static async Task<List<string>> NamesAsync(TestBrowser browser, string url)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, url);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().Select(p => p.GetProperty("displayName").GetString()!)];
    }
}
