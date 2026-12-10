using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Permissions;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// ADR 0074: pages in the library as guides are: tags (LIB-04), favourites (LIB-07), moving between folders with the
/// same permission checks (LIB-03), access given on a page to people (USR-05, USR-06), bulk actions (LIB-09) and paging.
/// Its own fixture, so the pages it makes and moves do not change what the other page tests see.
/// </summary>
public sealed class PageLibraryTests(PageFixture app) : IClassFixture<PageFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Olive => app.Browser(GuideFixture.Olive);

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    private TestBrowser Vic => app.Browser(GuideFixture.Vic);

    [Fact]
    public async Task Pages_have_tags_and_favourites_and_are_found_by_them_LIB_04_LIB_07()
    {
        var id = (await Ed.CreatePageAsync("Travel policy", app.Handbook.Id)).Id();
        var tags = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/tags", new { tags = new[] { "Finance", "travel" } }));
        tags.EnumerateArray().Select(t => t.GetProperty("name").GetString()).Should().Equal("Finance", "travel");
        var finance = tags.EnumerateArray().First().GetProperty("id").GetGuid();
        (await Vic.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/tags", new { tags = new[] { "Mine" } })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "Vic can only read the page");
        (await Ed.GetPageAsync(id)).GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Should().Equal("Finance", "travel");

        // The tag filters pages as it does guides, in the API and the library.
        (await ListAsync(Vic, $"tag={finance}")).Should().Equal(id);
        (await Vic.OpenAsync($"/w/acme?tag={finance}")).QuerySelectorAll("#page-list a[href^='/pages/']").Select(a => a.TextContent.Trim()).Should().Equal("Travel policy");
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain("page-tags");

        // Favourites are each person's own.
        (await Vic.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/favourite", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(Vic, "favourites=true")).Should().Equal(id);
        (await ListAsync(Ed, "favourites=true")).Should().BeEmpty();
        (await Vic.GetPageAsync(id)).GetProperty("isFavourite").GetBoolean().Should().BeTrue();
        var library = await Vic.OpenAsync("/w/acme?view=favourites");
        library.QuerySelector($"#page-list button[data-page-favourite='{id}']")!.GetAttribute("aria-pressed").Should().Be("true");
        (await Vic.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}/favourite", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(Vic, "favourites=true")).Should().BeEmpty();

        // The tags page counts pages too.
        var tagsPage = await Olive.OpenAsync("/w/acme/tags");
        tagsPage.QuerySelectorAll("#tag-table tbody tr").Single(r => r.QuerySelector("input[name=name]")!.GetAttribute("value") == "Finance")
            .QuerySelectorAll("td")[2].TextContent.Trim().Should().Be("1");
    }

    [Fact]
    public async Task Pages_move_between_folders_with_the_permission_checks_of_guides_LIB_03()
    {
        var id = (await Ed.CreatePageAsync("Payroll calendar", app.Handbook.Id)).Id();
        (await Vic.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/folder", new { folderId = app.Payroll.Id })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "moving needs Manage");
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/folder", new { folderId = app.Payroll.Id })).StatusCode.Should().Be(HttpStatusCode.NotFound, "Ed cannot see the Restricted folder");
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/folder", new { folderId = Guid.NewGuid() })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // A folder Ed can only read takes no pages from him.
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var archive = await app.Factory.CreateFolderAsync(acme, await app.Factory.UserIdAsync(GuideFixture.Olive), "Archive", restricted: true);
        var ed = await app.Factory.UserIdAsync(GuideFixture.Ed);
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{archive.Id}/access/users/{ed}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/folder", new { folderId = archive.Id }).RefusedAsync())
            .Should().Contain("You cannot move pages into that folder.");

        // The owner of the workspace moves it into the Restricted folder: Vic no longer sees it anywhere.
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/folder", new { folderId = app.Payroll.Id })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Ed.GetPageAsync(id)).GetProperty("folderId").GetGuid().Should().Be(app.Payroll.Id);
        (await Vic.GetAsync($"/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListAsync(Vic, "q=calendar")).Should().BeEmpty();
        (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AnyAsync(m => m.Type == "page.moved" && m.PayloadJson.Contains(id.ToString()), Ct))).Should().BeTrue();

        // Access given on the page alone lets Vic read it again (USR-05, USR-06).
        var vic = await app.Factory.UserIdAsync(GuideFixture.Vic);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{vic}", new { level = "View" })).StatusCode.Should().Be(HttpStatusCode.OK, "Ed owns the page, so he manages it");
        (await Vic.GetAsync($"/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var access = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}/access", null, antiforgery: false));
        access.GetProperty("entries").EnumerateArray().Select(e => (e.GetProperty("principalId").GetGuid(), e.GetProperty("level").GetString())).Should().Equal((vic, "View"));
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}/access", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "Vic can see the page but not manage it");
        (await Vic.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{vic}", new { level = "Manage" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{vic}", new { level = "Edit" }).RefusedAsync()).Should().Contain("is a Viewer in this workspace");
        var viewer = await Ed.OpenAsync($"/pages/{id}");
        viewer.QuerySelector("#share-dialog")!.GetAttribute("data-url").Should().Be($"/api/v1/pages/{id}");
        (await Vic.OpenAsync($"/pages/{id}")).QuerySelector("#share-page").Should().BeNull();
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}/access/users/{vic}", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Vic.GetAsync($"/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Bulk_actions_take_pages_with_guides_and_check_each_one_LIB_09()
    {
        var mine = (await Ed.CreatePageAsync("Checklist one", app.Handbook.Id)).Id();
        var also = (await Ed.CreatePageAsync("Checklist two", app.Handbook.Id)).Id();
        var hidden = (await Olive.CreatePageAsync("Payroll checklist", app.Payroll.Id)).Id();

        // The library lets pages be selected with guides.
        (await Ed.OpenAsync($"/w/acme?folder={app.Handbook.Id}")).QuerySelectorAll("#page-list input.page-select").Select(i => i.GetAttribute("value")).Should().Contain(mine.ToString());

        var tagged = await Ed.RunBulkAsync(app.Factory, new { action = "Tag", guideIds = new[] { app.Guide.Id }, pageIds = new[] { mine, also, hidden }, tag = "Checklists" });
        (tagged.Status, tagged.Total, tagged.Done, tagged.Skipped).Should().Be(("Completed", 4, 3, 1));
        tagged.SkippedGuides!.Should().ContainSingle().Which.Should().Be(new SkippedGuideDto(hidden, null, "The page was not found."));
        (await Ed.GetPageAsync(mine)).GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Should().Contain("Checklists");
        (await app.Factory.TagsOfAsync(app.Guide.Id)).Should().Contain("Checklists");

        var shared = await Ed.RunBulkAsync(app.Factory, new { action = "Share", pageIds = new[] { mine }, userId = await app.Factory.UserIdAsync(GuideFixture.Eve), permission = "Edit" });
        shared.Done.Should().Be(1);
        (await GuideData.QueryAsync(app.Factory, db => db.Grants.AnyAsync(g => g.ItemType == ItemType.Page && g.ItemId == mine && g.Level == AccessLevel.Edit, Ct))).Should().BeTrue();

        // ADR 0074: a bulk export holds pages too, in the formats pages are exported in.
        var exported = await Ed.RunBulkAsync(app.Factory, new { action = "Export", guideIds = new[] { app.Guide.Id }, pageIds = new[] { mine }, format = "Html" });
        (exported.Done, exported.Skipped).Should().Be((2, 0));
        var zip = Exports.ZipEntries(await (await Ed.GetAsync(exported.DownloadUrl!)).Content.ReadAsByteArrayAsync(Ct));
        zip.Select(e => e.Key).Should().Contain(k => k.StartsWith("Checklist one", StringComparison.Ordinal)).And.HaveCount(2);
        Encoding.UTF8.GetString(zip.Single(e => e.Key.StartsWith("Checklist one", StringComparison.Ordinal)).Value).Should().Contain("<h1>Checklist one</h1>");
        // ADR 0074 (amended 2026-12-10): in Markdown too, as page.md and its images; the guide file leaves pages out.
        var markdown = await Ed.RunBulkAsync(app.Factory, new { action = "Export", guideIds = new[] { app.Guide.Id }, pageIds = new[] { mine }, format = "Markdown" });
        (markdown.Done, markdown.Skipped).Should().Be((2, 0));
        var markdownZip = Exports.ZipEntries(await (await Ed.GetAsync(markdown.DownloadUrl!)).Content.ReadAsByteArrayAsync(Ct));
        Encoding.UTF8.GetString(markdownZip.Single(e => e.Key == "Checklist one/page.md").Value).Should().StartWith("# Checklist one\n");
        markdownZip.Select(e => e.Key).Should().Contain(k => k.EndsWith("/guide.md", StringComparison.Ordinal));
        var native = await Ed.RunBulkAsync(app.Factory, new { action = "Export", guideIds = new[] { app.Guide.Id }, pageIds = new[] { mine }, format = "Native" });
        native.SkippedGuides!.Single().Reason.Should().Be("Pages are not exported as Nabu guide files: this export leaves them out.");

        var moved = await Ed.RunBulkAsync(app.Factory, new { action = "Move", pageIds = new[] { also }, folderId = await PersonalSpaceAsync() });
        moved.Done.Should().Be(1);

        var deleted = await Ed.RunBulkAsync(app.Factory, new { action = "Delete", pageIds = new[] { mine, also } });
        (deleted.Done, deleted.Skipped).Should().Be((2, 0));
        (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{mine}", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await GuideData.QueryAsync(app.Factory, db => db.TrashEntries.CountAsync(e => e.ItemType == ItemType.Page && (e.ItemId == mine || e.ItemId == also), Ct))).Should().Be(2);
    }

    [Fact]
    public async Task Lists_of_pages_come_a_page_at_a_time()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var olive = await app.Factory.UserIdAsync(GuideFixture.Olive);
        var many = await app.Factory.CreateFolderAsync(acme, olive, "Many pages");
        for (var i = 1; i <= 22; i++)
        {
            await Olive.CreatePageAsync($"Page {i:00}", many.Id);
        }

        var response = await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages?folder={many.Id}&sort=name&pageSize=10&page=3", null, antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("X-Total-Count").Should().Equal("22");
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().Select(p => p.GetProperty("title").GetString()).Should().Equal("Page 21", "Page 22");
        (await Vic.SendJsonAsync(HttpMethod.Get, "/api/v1/pages?sort=sideways", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var first = await Vic.OpenAsync($"/w/acme?folder={many.Id}&sort=name");
        first.QuerySelectorAll("#page-list li.page-item").Should().HaveCount(20);
        first.QuerySelector("#page-list-pages a[href*='pp=2']").Should().NotBeNull();
        var second = await Vic.OpenAsync($"/w/acme?folder={many.Id}&sort=name&pp=2");
        second.QuerySelectorAll("#page-list li.page-item a[href^='/pages/']").Select(a => a.TextContent.Trim()).Should().Equal("Page 21", "Page 22");
    }

    [Fact]
    public async Task NFR03_lists_of_pages_follow_a_cursor_in_a_header_ADR_0080()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var olive = await app.Factory.UserIdAsync(GuideFixture.Olive);
        var folder = await app.Factory.CreateFolderAsync(acme, olive, "Leaves");
        for (var i = 1; i <= 5; i++)
        {
            await Olive.CreatePageAsync(i == 5 ? "Leaf 1" : $"Leaf {i}", folder.Id);
        }

        foreach (var sort in new[] { "newest", "oldest", "name", "namedescending", "created", "createdoldest" })
        {
            var all = await ListAsync(Vic, $"folder={folder.Id}&sort={sort}");
            all.Should().HaveCount(5);
            var paged = new List<Guid>();
            var query = $"folder={folder.Id}&sort={sort}&pageSize=2";
            while (true)
            {
                var response = await Vic.SendJsonAsync(HttpMethod.Get, "/api/v1/pages?" + query, null, antiforgery: false);
                response.Headers.GetValues("X-Total-Count").Should().Equal("5");
                paged.AddRange((await JsonAsync(Task.FromResult(response))).EnumerateArray().Select(p => p.GetProperty("id").GetGuid()));
                if (!response.Headers.TryGetValues("X-Next-Cursor", out var next))
                {
                    break;
                }

                query = $"folder={folder.Id}&sort={sort}&pageSize=2&cursor={Uri.EscapeDataString(next.Single())}";
            }

            paged.Should().Equal(all, $"sort={sort} gives every page once, in order, two at a time");
        }

        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages?folder={folder.Id}&sort=mostviewed&pageSize=2", null, antiforgery: false)).Headers.Contains("X-Next-Cursor")
            .Should().BeFalse("most viewed pages by number only");
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages?folder={folder.Id}&cursor=nonsense", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Pages_are_found_by_the_words_of_their_blocks_as_guides_are_by_their_steps_LIB_02()
    {
        // NFR-03 (ADR 0080): a full-text index on every word of a page, filled in the background.
        var id = (await Ed.CreatePageAsync("Wombat handbook", app.Handbook.Id)).Id();
        var heading = await Ed.AddBlockAsync(id, "Heading", new { text = "Quokka feeding", level = 2 });
        await Ed.AddBlockAsync(id, "Text", new { html = "<p>Bring the <strong>numbat</strong> crate.</p>" });
        await Ed.AddBlockAsync(id, "Callout", new { html = "<p>Mind the dingoes.</p>", calloutStyle = "Warning" });
        var hidden = (await Olive.CreatePageAsync("Payroll wombat notes", app.Payroll.Id)).Id();
        await Olive.AddBlockAsync(hidden, "Text", new { html = "<p>The numbat budget.</p>" });

        (await ListUntilAsync(Olive, "q=numbat", found => found.Contains(id) && found.Contains(hidden))).Should().BeEquivalentTo([id, hidden]);
        (await ListAsync(Vic, "q=numbat")).Should().Equal([id], "rich text is searched, and only pages Vic can see");
        (await ListAsync(Vic, "q=quokka")).Should().Equal([id], "headings are searched");
        (await ListAsync(Vic, "q=dingo")).Should().Equal([id], "callouts are searched, by the start of a word");
        (await ListAsync(Vic, "q=wombat numbat")).Should().Equal([id], "the title and the blocks together");
        (await ListAsync(Vic, "q=numbat kangaroo")).Should().BeEmpty("every word must match");
        (await ListAsync(Vic, "q=umbat")).Should().BeEmpty("full-text search matches the start of words");
        (await Vic.OpenAsync("/w/acme?q=quokka")).QuerySelectorAll("#page-list a[href^='/pages/']").Select(a => a.TextContent.Trim()).Should().Equal("Wombat handbook");

        // Edits are followed: a heading's new words are found, its old ones no longer.
        await Ed.UpdatedBlockAsync(id, heading, new { text = "Bilby feeding" });
        (await ListUntilAsync(Vic, "q=bilby", found => found.Contains(id))).Should().Equal(id);
        (await ListUntilAsync(Vic, "q=quokka", found => !found.Contains(id))).Should().BeEmpty();

        // Without Full-Text Search the same rule applies with simple matching (ADR 0014).
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var off = new Nabu.Infrastructure.Data.FullTextSearch(
            Microsoft.Extensions.Options.Options.Create(new Nabu.Infrastructure.Data.DatabaseOptions { FullTextSearch = false }),
            TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Nabu.Infrastructure.Data.FullTextSearch>.Instance);
        var pages = ActivatorUtilities.CreateInstance<Nabu.Infrastructure.Pages.PageService>(scope.ServiceProvider, off);
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var vic = await app.Factory.UserIdAsync(GuideFixture.Vic);
        async Task<IEnumerable<Guid>> FindAsync(string q) =>
            (await pages.ListAsync(acme, vic, Nabu.Core.Workspaces.WorkspaceRole.Viewer, new Nabu.Infrastructure.Guides.LibraryQuery(q), Ct)).Items.Select(p => p.Id);
        (await FindAsync("numbat bilby")).Should().Equal(id);
        (await FindAsync("umbat")).Should().Equal([id], "simple matching also finds the middle of words");
        (await FindAsync("numbat kangaroo")).Should().BeEmpty();
    }

    [Fact]
    public async Task Pages_have_scopes_of_their_own_and_the_guide_scopes_do_not_reach_them()
    {
        var id = (await Ed.CreatePageAsync("Token page", app.Handbook.Id)).Id();
        var pagesOnly = await Ed.CreateTokenAsync("Pages only", ["pages:read"]);
        (await app.Factory.ApiGetAsync(pagesOnly, $"/api/v1/pages/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(pagesOnly, "/api/v1/pages")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(pagesOnly, $"/api/v1/guides/{app.Guide.Id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "pages:read reaches no guides");
        (await app.Factory.ApiAsync(pagesOnly, HttpMethod.Put, $"/api/v1/pages/{id}/favourite")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "changes need pages:write");

        // SEC-08 (ADR 0084): the guide scopes reach no pages. Tokens made before pages had scopes of their own were
        // given the page scopes when Nabu was upgraded (UpgradeFromV05Tests).
        var guides = await Ed.CreateTokenAsync("Guides", ["guides:read", "guides:write"]);
        var refused = await app.Factory.ApiGetAsync(guides, $"/api/v1/pages/{id}");
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "reading pages needs pages:read");
        refused.Headers.WwwAuthenticate.ToString().Should().Contain("scope=\"pages:read\"");
        (await app.Factory.ApiGetAsync(guides, "/api/v1/pages")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Factory.ApiAsync(guides, HttpMethod.Put, $"/api/v1/pages/{id}/favourite")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "changing pages needs pages:write");
        (await app.Factory.ApiGetAsync(guides, $"/api/v1/guides/{app.Guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var both = await Ed.CreateTokenAsync("Both", ["pages:read", "pages:write"]);
        (await app.Factory.ApiAsync(both, HttpMethod.Put, $"/api/v1/pages/{id}/favourite")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.ApiAsync(both, HttpMethod.Delete, $"/api/v1/pages/{id}/favourite")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Factory.ApiAsync(both, HttpMethod.Get, $"/api/v1/pages/{id}/access")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "access needs the sharing scope");
    }

    private async Task<Guid> PersonalSpaceAsync()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        return (await app.Factory.PersonalSpaceAsync(acme, await app.Factory.UserIdAsync(GuideFixture.Ed)))!.Id;
    }

    private static async Task<List<Guid>> ListAsync(TestBrowser browser, string query)
    {
        var list = await JsonAsync(browser.SendJsonAsync(HttpMethod.Get, "/api/v1/pages?" + query, null, antiforgery: false));
        return [.. list.EnumerateArray().Select(p => p.GetProperty("id").GetGuid())];
    }

    /// <summary>Lists until <paramref name="done"/> holds (Full-Text Search indexes in the background) or 45 seconds pass.</summary>
    private static async Task<List<Guid>> ListUntilAsync(TestBrowser browser, string query, Func<List<Guid>, bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (true)
        {
            var found = await ListAsync(browser, query);
            if (done(found) || DateTime.UtcNow > deadline)
            {
                return found;
            }

            await Task.Delay(250, Ct);
        }
    }

    private static async Task<JsonElement> JsonAsync(Task<HttpResponseMessage> sending)
    {
        var response = await sending;
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
