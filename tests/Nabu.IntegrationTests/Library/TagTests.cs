using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Library;

/// <summary>LIB-04 tags, LIB-07 favourites and LIB-10 statuses, through the API and the pages that use them.</summary>
public sealed class TagTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Olive = "owner@example.com";
    private const string Ed = "ed@example.com";
    private const string Vi = "vi@example.com";

    private NabuAppFactory _factory = null!;
    private Guid _workspace;
    private SeededGuide _guide = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var olive = await _factory.CreateOwnerOfNewWorkspaceAsync(Olive, "Acme");
        _workspace = await _factory.WorkspaceIdAsync("Acme");
        await _factory.AddMemberAsync(_workspace, Ed, WorkspaceRole.Editor);
        await _factory.AddMemberAsync(_workspace, Vi, WorkspaceRole.Viewer);
        var finance = await _factory.CreateFolderAsync(_workspace, olive, "Finance");
        _guide = await _factory.CreateGuideAsync(Ed, "How to file an expense", finance.Id);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Editors_tag_guides_and_make_new_tags_by_typing_new_names()
    {
        using var ed = await SignInAsync(Ed);

        var tagged = await SetTagsAsync(ed, "Finance", " finance ", "Travel   policy");
        tagged.StatusCode.Should().Be(HttpStatusCode.OK);
        (await NamesAsync(tagged)).Should().Equal("Finance", "Travel policy");
        (await _factory.QueryAsync(db => db.Tags.Select(t => t.NormalizedName).ToListAsync(Ct))).Should().BeEquivalentTo("FINANCE", "TRAVEL POLICY");

        // Matching is by name whatever the case; taking a tag off a guide keeps the tag.
        (await NamesAsync(await SetTagsAsync(ed, "TRAVEL POLICY"))).Should().Equal("Travel policy");
        (await _factory.QueryAsync(db => db.Tags.CountAsync(Ct))).Should().Be(2);
        (await _factory.QueryAsync(db => db.ItemTags.CountAsync(Ct))).Should().Be(1);
        (await _factory.EventsAsync("guide.updated")).Should().HaveCount(2).And.OnlyContain(e => e.Contains("\"tags\""));

        (await SetTagsAsync(ed, [.. Enumerable.Range(1, 21).Select(i => $"Tag {i}")])).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await SetTagsAsync(ed, new string('x', 51))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var list = await ed.SendJsonAsync(HttpMethod.Get, "/api/v1/tags");
        (await NamesAsync(list)).Should().Equal("Finance", "Travel policy");

        // A Viewer reads tags but cannot change them.
        using var vi = await SignInAsync(Vi);
        (await SetTagsAsync(vi, "Mine")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admins_rename_and_delete_tags_on_every_guide_at_once()
    {
        using var ed = await SignInAsync(Ed);
        await SetTagsAsync(ed, "Finance", "HR");
        var other = await _factory.CreateGuideAsync(Olive, "Payroll");
        using var olive = await SignInAsync(Olive);
        await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{other.Id}/tags", new { tags = new[] { "finance" } });

        var page = await olive.OpenAsync("/Workspace/Tags");
        page.QuerySelectorAll("#tag-table tbody tr").Select(r => r.QuerySelector("input[name=name]")!.GetAttribute("value") + " " + r.QuerySelectorAll("td")[1].TextContent.Trim())
            .Should().Equal("Finance 2", "HR 1");

        await olive.SubmitAsync(olive.FormNear("form[action*='handler=Rename']", "2"), new Dictionary<string, string?> { ["name"] = "hr" });
        await olive.OpenAsync("/Workspace/Tags");
        olive.Messages().Should().Contain("There is already a tag called hr.");

        await olive.SubmitAsync(olive.FormNear("form[action*='handler=Rename']", "2"), new Dictionary<string, string?> { ["name"] = "Money" });
        (await NamesAsync(await olive.SendJsonAsync(HttpMethod.Get, "/api/v1/tags"))).Should().Equal("HR", "Money");
        (await _factory.QueryAsync(db => db.ItemTags.CountAsync(Ct))).Should().Be(3, "renaming keeps the tag on every guide");

        await olive.OpenAsync("/Workspace/Tags");
        var delete = olive.FormNear("form[action*='handler=Delete']", "Money");
        delete.GetAttribute("data-confirm").Should().Contain("comes off every guide");
        await olive.SubmitAsync(delete);
        (await _factory.QueryAsync(db => db.ItemTags.CountAsync(Ct))).Should().Be(1);
        (await _factory.EventsAsync("tag.renamed")).Should().ContainSingle();
        (await _factory.EventsAsync("tag.deleted")).Should().ContainSingle();

        // LIB-04: a colour from the palette, shown on the chips; anything else is refused.
        var money = await _factory.QueryAsync(db => db.Tags.Where(t => t.Name == "HR").Select(t => t.Id).SingleAsync(Ct));
        (await olive.SendJsonAsync(HttpMethod.Patch, $"/api/v1/tags/{money}", new { colour = "green" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await olive.SendJsonAsync(HttpMethod.Patch, $"/api/v1/tags/{money}", new { colour = "#ff0000" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var listed = (await (await olive.SendJsonAsync(HttpMethod.Get, "/api/v1/tags")).Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().Single();
        listed.GetProperty("colour").GetString().Should().Be("green");
        (await ed.OpenAsync("/")).QuerySelector(".guide-card-tags a")!.ClassList.Should().Contain("tag-colour-green");
        var tagsPage = await olive.OpenAsync("/Workspace/Tags");
        tagsPage.QuerySelector($"#tag-colour-{money} option[selected]")!.GetAttribute("value").Should().Be("green");

        // Only admins manage tags.
        var hr = await _factory.QueryAsync(db => db.Tags.Select(t => t.Id).SingleAsync(Ct));
        (await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/tags/{hr}", new { name = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/tags/{hr}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ed.GetAsync("/w/acme/tags")).StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await olive.SendJsonAsync(HttpMethod.Patch, $"/api/v1/tags/{Guid.NewGuid()}", new { name = "Mine" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Favourites_belong_to_one_person()
    {
        using var ed = await SignInAsync(Ed);
        using var vi = await SignInAsync(Vi);

        (await ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guide.Id}/favourite")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guide.Id}/favourite")).StatusCode.Should().Be(HttpStatusCode.NoContent, "marking twice is harmless");
        (await vi.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guide.Id}/favourite")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _factory.QueryAsync(db => db.Favourites.CountAsync(Ct))).Should().Be(2);

        (await vi.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{_guide.Id}/favourite")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var edId = await _factory.UserIdAsync(Ed);
        (await _factory.QueryAsync(db => db.Favourites.Select(f => f.UserId).ToListAsync(Ct))).Should().Equal(edId);

        var hidden = await _factory.CreateGuideAsync(Olive, "Olive's own");
        (await vi.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{hidden.Id}/favourite")).StatusCode.Should().Be(HttpStatusCode.NotFound, "it is in Olive's personal space");
    }

    [Fact]
    public async Task A_guide_can_be_in_review_or_archived()
    {
        using var ed = await SignInAsync(Ed);
        var rowVersion = (await (await ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_guide.Id}")).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rowVersion").GetString();

        foreach (var status in new[] { "InReview", "Archived", "Published", "Draft" })
        {
            var saved = await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{_guide.Id}", new { rowVersion, status });
            saved.StatusCode.Should().Be(HttpStatusCode.OK, status);
            var body = await saved.Content.ReadFromJsonAsync<JsonElement>(Ct);
            body.GetProperty("status").GetString().Should().Be(status);
            rowVersion = body.GetProperty("rowVersion").GetString();
        }

        (await _factory.EventsAsync("guide.status_changed")).Should().HaveCount(4);
        (await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{_guide.Id}", new { rowVersion, status = "Deleted" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // The editor offers the four statuses.
        var editor = await ed.OpenAsync($"/guides/{_guide.Id}/edit");
        editor.QuerySelectorAll("#guide-status option").Select(o => o.GetAttribute("value")).Should().Equal("Draft", "InReview", "Published", "Archived");
    }

    private async Task<TestBrowser> SignInAsync(string email)
    {
        var browser = new TestBrowser(_factory);
        (await browser.SignInAsync(email)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        return browser;
    }

    private Task<HttpResponseMessage> SetTagsAsync(TestBrowser browser, params string[] tags) =>
        browser.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guide.Id}/tags", new { tags });

    private static async Task<List<string>> NamesAsync(HttpResponseMessage response) =>
        [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().Select(t => t.GetProperty("name").GetString()!)];
}
