using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// LIB-01 and LIB-02: the library lists and searches only the guides a person can see. Search uses SQL Server
/// Full-Text Search, whose indexes fill in the background, so tests wait until a guide they just created is found
/// before asserting what is not found. Each test uses words of its own so tests do not see each other's guides.
/// </summary>
public sealed class LibraryTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static readonly TimeSpan IndexingTimeout = TimeSpan.FromSeconds(45);

    [Fact]
    public async Task The_full_text_indexes_exist_after_start_up()
    {
        var count = await GuideData.QueryAsync(app.Factory, db => db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.fulltext_indexes WHERE [object_id] IN (OBJECT_ID(N'Guides'), OBJECT_ID(N'Steps'), OBJECT_ID(N'PageSearchTexts'), OBJECT_ID(N'GuidePublishedSearchTexts'), OBJECT_ID(N'PagePublishedSearchTexts'))")
            .SingleAsync(TestContext.Current.CancellationToken));

        count.Should().Be(5, "LIB-02 (ADR 0080): pages have an index of their own; COL-04 (ADR 0058): so do published versions' words");
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var fullText = scope.ServiceProvider.GetRequiredService<FullTextSearch>();
        (await fullText.IsAvailableAsync(scope.ServiceProvider.GetRequiredService<NabuDbContext>(), TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task A_word_that_appears_only_in_one_step_finds_the_guide()
    {
        // Acceptance criterion 8.
        var id = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Quarterly close", steps: ["Open the ledger", "Click the Zanzibarian reconciliation button", "Sign off"]);

        (await SearchUntilFoundAsync(GuideFixture.Ed, "zanzibar", id)).Should().Contain(id, "a word's start is enough");
        (await SearchAsync(GuideFixture.Ed, "Zanzibarian")).Should().Equal(id);

        var page = await app.Browser(GuideFixture.Ed).OpenAsync("/?q=zanzibar");
        page.QuerySelectorAll("#guide-list [data-guide-id]").Select(e => e.GetAttribute("data-guide-id")).Should().Equal(id.ToString());
        page.QuerySelector("#library-count")!.TextContent.Should().Contain("1 guide matching “zanzibar”");
        page.QuerySelector("#library-q")!.GetAttribute("value").Should().Be("zanzibar");
        page.QuerySelector($"#guide-list a[href='/guides/{id}']")!.TextContent.Should().Be("Quarterly close");
    }

    [Fact]
    public async Task Search_follows_edits_to_titles_and_steps_and_leaves_out_steps_in_the_trash()
    {
        var id = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Walrus rota", steps: ["Feed the narwhal", "Count the penguins"]);
        (await SearchUntilFoundAsync(GuideFixture.Ed, "narwhal", id)).Should().Contain(id);

        // NFR-03 (ADR 0070): the guide's words (one indexed column, kept by triggers) follow whatever is saved.
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            var steps = await db.Steps.Where(s => s.GuideId == id).OrderBy(s => s.SortOrder).ToListAsync(TestContext.Current.CancellationToken);
            steps[0].InstructionText = "Feed the axolotl";
            steps[0].InstructionHtml = "<p>Feed the axolotl</p>";
            steps[1].DeletedUtc = DateTime.UtcNow;
            (await db.Guides.SingleAsync(g => g.Id == id, TestContext.Current.CancellationToken)).Title = "Capybara rota";
        });

        (await SearchUntilFoundAsync(GuideFixture.Ed, "axolotl", id)).Should().Contain(id, "a step's new words are found");
        (await SearchUntilFoundAsync(GuideFixture.Ed, "capybara", id)).Should().Contain(id, "the new title is found");
        (await SearchUntilGoneAsync(GuideFixture.Ed, "narwhal", id)).Should().NotContain(id, "the step's old words are gone");
        (await SearchAsync(GuideFixture.Ed, "walrus")).Should().NotContain(id, "the old title is gone");
        (await SearchAsync(GuideFixture.Ed, "penguins")).Should().NotContain(id, "a step in the trash does not count");
    }

    [Fact]
    public async Task Every_word_must_appear_somewhere_in_the_title_description_or_steps()
    {
        var id = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Onboard a Kestrel contractor", "Covers the Pelican portal.", ["Press Quokka"]);

        (await SearchUntilFoundAsync(GuideFixture.Ed, "kestrel pelican quokka", id)).Should().Equal(id);
        (await SearchAsync(GuideFixture.Ed, "pelic")).Should().Equal([id], "description words are searched");
        (await SearchAsync(GuideFixture.Ed, "onboard kestrel")).Should().Equal([id], "title words are searched");
        (await SearchAsync(GuideFixture.Ed, "kestrel walrus")).Should().BeEmpty("every word must match");
        (await SearchAsync(GuideFixture.Ed, "estrel")).Should().BeEmpty("full-text search matches the start of words");
    }

    [Fact]
    public async Task Search_shows_only_guides_the_person_can_see()
    {
        var eds = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Mongoose rota", steps: ["Assign the mongoose shift"]);
        await app.Factory.ShareAsync(eds, GuideFixture.Vic, SharePermission.View);
        var mallorys = await app.Factory.CreateTextGuideAsync(GuideFixture.Mallory, "Mongoose plans in Globex");

        (await SearchUntilFoundAsync(GuideFixture.Ed, "mongoose", eds)).Should().Equal(eds);
        (await SearchUntilFoundAsync(GuideFixture.Mallory, "mongoose", mallorys)).Should().Equal([mallorys], "another workspace's guide is never found");
        (await SearchAsync(GuideFixture.Ada, "mongoose")).Should().Equal([eds], "admins see every guide in their workspace");
        (await SearchAsync(GuideFixture.Vic, "mongoose")).Should().Equal([eds], "Vic has a share");
        (await SearchAsync(GuideFixture.Nia, "mongoose")).Should().BeEmpty("Nia has no share");

        using var bearer = await app.BearerAsync(GuideFixture.Mallory);
        var body = await bearer.GetFromJsonAsync<JsonElement>("/api/v1/guides?q=mongoose", TestContext.Current.CancellationToken);
        Ids(body).Should().Equal(mallorys);
    }

    [Fact]
    public async Task Deleted_guides_are_not_found()
    {
        var id = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Ocelot feeding", steps: ["Fill the ocelot bowl"]);
        (await SearchUntilFoundAsync(GuideFixture.Ed, "ocelot", id)).Should().Equal(id);

        (await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await SearchAsync(GuideFixture.Ed, "ocelot")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("*")]
    [InlineData("\"unterminated")]
    [InlineData("NEAR((a, b), 2) OR ~ FORMSOF(INFLECTIONAL, run)")]
    [InlineData("'; DROP TABLE Guides; --")]
    [InlineData("%_[^]")]
    [InlineData("and or not")]
    [InlineData("\t\r\n")]
    public async Task Any_search_text_is_safe(string q)
    {
        var api = await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Get, $"/api/v1/guides?q={Uri.EscapeDataString(q)}", antiforgery: false);
        api.StatusCode.Should().Be(HttpStatusCode.OK);

        var page = await app.Browser(GuideFixture.Ed).GetAsync($"/w/acme?q={Uri.EscapeDataString(q)}");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GuideData.QueryAsync(app.Factory, db => db.Guides.AnyAsync(TestContext.Current.CancellationToken))).Should().BeTrue();
    }

    [Fact]
    public async Task A_long_search_is_cut_and_returns_normally()
    {
        var response = await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Get, "/api/v1/guides?q=" + string.Join("+", Enumerable.Repeat("verylongword", 100)), antiforgery: false);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("search").GetString()
            .Should().Be("verylongword veryl", "repeated words count once and the text is cut after 200 characters");
    }

    [Fact]
    public async Task Results_are_sorted_by_last_update_and_paged()
    {
        var now = DateTime.UtcNow;
        var old = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Narwhal inventory (old)", updatedUtc: now.AddDays(-3));
        var middle = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Narwhal inventory (middle)", updatedUtc: now.AddDays(-2));
        var recent = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Narwhal inventory (recent)", updatedUtc: now.AddDays(-1));
        await SearchUntilFoundAsync(GuideFixture.Ed, "narwhal", old);
        await SearchUntilCountAsync(GuideFixture.Ed, "narwhal", 3);

        (await SearchAsync(GuideFixture.Ed, "narwhal")).Should().Equal(recent, middle, old);
        (await SearchAsync(GuideFixture.Ed, "narwhal", "&sort=oldest")).Should().Equal(old, middle, recent);
        (await SearchAsync(GuideFixture.Ed, "narwhal", "&sort=NEWEST")).Should().Equal(recent, middle, old);

        var first = await GetJsonAsync("/api/v1/guides?q=narwhal&pageSize=2");
        first.GetProperty("total").GetInt32().Should().Be(3);
        Ids(first).Should().Equal(recent, middle);
        Ids(await GetJsonAsync("/api/v1/guides?q=narwhal&pageSize=2&page=2")).Should().Equal(old);

        var page = await app.Browser(GuideFixture.Ed).OpenAsync("/?q=narwhal&sort=oldest");
        page.QuerySelectorAll("#guide-list [data-guide-id]").Select(e => e.GetAttribute("data-guide-id")).Should().Equal(old.ToString(), middle.ToString(), recent.ToString());
        page.QuerySelector("#library-sort option[value='oldest']")!.HasAttribute("selected").Should().BeTrue();

        (await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Get, "/api/v1/guides?sort=1", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Get, "/api/v1/guides?sort=title", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task NFR03_the_api_pages_through_guides_by_cursor_in_every_order_but_most_viewed_ADR_0080()
    {
        // Two guides with the same title, changed at the same moment: ties go by ID, as the list orders them.
        var now = DateTime.UtcNow;
        var tie = now.AddDays(-1);
        var ids = new List<Guid>
        {
            await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Okapi feeding", updatedUtc: tie),
            await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Okapi feeding", updatedUtc: tie),
            await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Okapi bedding", updatedUtc: now.AddDays(-2)),
            await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Okapi health", updatedUtc: now.AddDays(-3)),
            await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Okapi visits", updatedUtc: now.AddDays(-4)),
        };
        await SearchUntilCountAsync(GuideFixture.Ed, "okapi", ids.Count);

        foreach (var sort in new[] { "newest", "oldest", "name", "namedescending", "created", "createdoldest" })
        {
            var all = Ids(await GetJsonAsync($"/api/v1/guides?q=okapi&sort={sort}&pageSize=100"));
            all.Should().BeEquivalentTo(ids);
            var answer = await GetJsonAsync($"/api/v1/guides?q=okapi&sort={sort}&pageSize=2");
            answer.GetProperty("page").GetInt32().Should().Be(1);
            var paged = Ids(answer);
            while (NextCursor(answer) is { } cursor)
            {
                answer = await GetJsonAsync($"/api/v1/guides?q=okapi&sort={sort}&pageSize=2&cursor={Uri.EscapeDataString(cursor)}");
                (answer.GetProperty("page").GetInt32(), answer.GetProperty("total").GetInt32()).Should().Be((0, ids.Count), "a page found by its cursor has no number");
                paged.AddRange(Ids(answer));
            }

            paged.Should().Equal(all, $"sort={sort} gives every guide once, in order, two at a time");
        }

        // Most viewed, and guides on a site's page first, page by number only; a cursor from elsewhere is refused.
        NextCursor(await GetJsonAsync("/api/v1/guides?q=okapi&sort=mostviewed&pageSize=1")).Should().BeNull();
        var byName = Uri.EscapeDataString(NextCursor(await GetJsonAsync("/api/v1/guides?q=okapi&sort=name&pageSize=1"))!);
        foreach (var refused in new[] { $"sort=oldest&cursor={byName}", "sort=name&cursor=not-a-cursor", $"sort=mostviewed&cursor={byName}", $"sort=name&site={Uri.EscapeDataString("https://okapi.example.com/feed")}&cursor={byName}" })
        {
            var response = await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Get, $"/api/v1/guides?q=okapi&{refused}", antiforgery: false);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused);
            (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("errors").TryGetProperty("cursor", out _).Should().BeTrue();
        }

        // A guide leaving the list shifts a page by number, never the page after a cursor.
        var first = await GetJsonAsync("/api/v1/guides?q=okapi&pageSize=2");
        var shown = Ids(first);
        (await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{shown[0]}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var left = Ids(await GetJsonAsync("/api/v1/guides?q=okapi&pageSize=100"));
        left.Should().HaveCount(ids.Count - 1).And.StartWith(shown[1]);
        Ids(await GetJsonAsync($"/api/v1/guides?q=okapi&pageSize=2&cursor={Uri.EscapeDataString(NextCursor(first)!)}")).Should().Equal(left.Skip(1).Take(2));
        Ids(await GetJsonAsync("/api/v1/guides?q=okapi&pageSize=2&page=2")).Should().Equal(left.Skip(2).Take(2), "by number, the guide after the first page is skipped");
    }

    [Fact]
    public async Task The_library_page_pages_through_many_guides()
    {
        var now = DateTime.UtcNow;
        var ids = new List<Guid>();
        for (var i = 0; i < GuideLibrary.DefaultPageSize + 2; i++)
        {
            ids.Add(await app.Factory.CreateTextGuideAsync(GuideFixture.Nia, $"Pangolin checklist {i}", updatedUtc: now.AddMinutes(-i)));
        }

        await SearchUntilCountAsync(GuideFixture.Nia, "pangolin", ids.Count);

        var first = await app.Browser(GuideFixture.Nia).OpenAsync("/?q=pangolin");
        first.QuerySelectorAll("#guide-list [data-guide-id]").Should().HaveCount(GuideLibrary.DefaultPageSize);
        var next = first.QuerySelectorAll(".pagination a.page-link").Single(a => a.TextContent == "Next").GetAttribute("href");
        next.Should().StartWith("/w/acme?q=pangolin&p=2&after=", "NFR-03: the next page is found by its cursor, however deep");
        first.QuerySelectorAll(".pagination a.page-link").Single(a => a.TextContent == "2").GetAttribute("href")
            .Should().Be(next, "the number of the next page is the same link");

        var expected = ids.Skip(GuideLibrary.DefaultPageSize).Select(i => i.ToString()).ToList();
        var second = await app.Browser(GuideFixture.Nia).OpenAsync(next!);
        second.QuerySelectorAll("#guide-list [data-guide-id]").Select(e => e.GetAttribute("data-guide-id")).Should().Equal(expected);
        second.QuerySelector(".pagination [aria-current='page']")!.TextContent.Should().Be("2");
        second.QuerySelectorAll(".pagination a.page-link").Single(a => a.TextContent == "Previous").GetAttribute("href").Should().Be("/w/acme?q=pangolin");

        // A cursor that does not fit (made up, or from another order) is ignored: the page is found by its number.
        foreach (var url in new[] { "/w/acme?q=pangolin&p=2", "/w/acme?q=pangolin&p=2&after=not-a-cursor", $"/w/acme?q=pangolin&p=2&sort=name&{next!.Split('&').Last()}" })
        {
            var page = await app.Browser(GuideFixture.Nia).OpenAsync(url);
            page.QuerySelectorAll("#guide-list [data-guide-id]").Should().HaveCount(url.Contains("sort=name", StringComparison.Ordinal) ? 2 : expected.Count, url);
            page.QuerySelector(".pagination [aria-current='page']")!.TextContent.Should().Be("2", url);
        }
    }

    [Fact]
    public async Task Without_full_text_search_the_same_rules_apply_with_simple_matching()
    {
        var id = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Platypus care", "Weekly.", ["Check the burrow temperature"]);
        var ed = await app.Factory.UserIdAsync(GuideFixture.Ed);
        var nia = await app.Factory.UserIdAsync(GuideFixture.Nia);
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);

        await using var scope = app.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var off = new FullTextSearch(Options.Create(new DatabaseOptions { FullTextSearch = false }), TimeProvider.System, NullLogger<FullTextSearch>.Instance);
        var library = new GuideLibrary(db, scope.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Permissions.IPermissionService>(), off, scope.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Library.TagService>(), scope.ServiceProvider.GetRequiredService<ApprovalPolicy>());

        async Task<IEnumerable<Guid>> FindAsync(Guid userId, WorkspaceRole role, string q) =>
            (await library.ListAsync(acme, userId, role, new LibraryQuery(q), TestContext.Current.CancellationToken)).Items.Select(i => i.Id);

        (await FindAsync(ed, WorkspaceRole.Editor, "platypus burrow")).Should().Equal(id);
        (await FindAsync(ed, WorkspaceRole.Editor, "atypu")).Should().Equal([id], "simple matching also finds the middle of words");
        (await FindAsync(ed, WorkspaceRole.Editor, "platypus lemur")).Should().BeEmpty();
        (await FindAsync(nia, WorkspaceRole.Editor, "platypus")).Should().BeEmpty("Nia cannot see Ed's guide");
        (await FindAsync(ed, WorkspaceRole.Editor, "50%_[x]")).Should().NotContain(id, "wildcards are matched literally");
    }

    [Fact]
    public async Task Cards_show_the_thumbnail_address_owner_and_share()
    {
        var page = await app.Browser(GuideFixture.Vic).OpenAsync("/");

        var card = page.QuerySelector($"[data-guide-id='{app.Guide.Id}']");
        card.Should().NotBeNull("Vic has a share of Ed's guide");
        card!.QuerySelector("img.guide-thumb")!.GetAttribute("src").Should().Be($"/guides/{app.Guide.Id}/thumbnail");
        card.TextContent.Should().Contain("How to file an expense").And.Contain("2 steps").And.Contain("Shared with you").And.Contain("Draft");
        page.Body!.InnerHtml.Should().NotContain("/media/", "pages use addresses that check access on every request");
    }

    [Fact]
    public async Task Editors_can_start_a_manual_guide_but_viewers_cannot()
    {
        var ed = app.Browser(GuideFixture.Ed);
        await ed.OpenAsync("/");
        var response = await ed.SubmitAsync("form[action*='handler=NewGuide']");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = TestBrowser.Location(response);
        location.Should().MatchRegex("^/guides/[0-9a-f-]{36}/edit$", "EDT-03: a new manual guide opens in the editor");
        var editor = await ed.OpenAsync(location);
        editor.QuerySelector("#editor-data")!.TextContent.Should().Contain($"\"title\":\"{GuideService.UntitledTitle}\"").And.Contain("\"steps\":[]");

        var vic = app.Browser(GuideFixture.Vic);
        var home = await vic.OpenAsync("/");
        home.QuerySelector("form[action*='handler=NewGuide']").Should().BeNull();
        var token = await vic.AntiforgeryTokenAsync();
        using var form = new FormUrlEncodedContent([new("__RequestVerificationToken", token)]);
        var forged = await vic.Client.PostAsync(new Uri("/w/acme?handler=NewGuide", UriKind.Relative), form, TestContext.Current.CancellationToken);
        forged.StatusCode.Should().Be(HttpStatusCode.Redirect);
        TestBrowser.Location(forged).Should().Be("/w/acme");
        var vicId = await app.Factory.UserIdAsync(GuideFixture.Vic);
        (await GuideData.QueryAsync(app.Factory, db => db.Guides.CountAsync(g => g.OwnerId == vicId, TestContext.Current.CancellationToken))).Should().Be(0);
    }

    private async Task<JsonElement> GetJsonAsync(string url, string person = GuideFixture.Ed)
    {
        var response = await app.Browser(person).SendJsonAsync(HttpMethod.Get, url, antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK, url);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    private async Task<List<Guid>> SearchAsync(string person, string q, string extra = "") =>
        Ids(await GetJsonAsync($"/api/v1/guides?q={Uri.EscapeDataString(q)}{extra}", person));

    /// <summary>Searches until <paramref name="expected"/> is found (the full-text index fills in the background).</summary>
    private async Task<List<Guid>> SearchUntilFoundAsync(string person, string q, Guid expected)
    {
        var deadline = DateTime.UtcNow + IndexingTimeout;
        while (true)
        {
            var ids = await SearchAsync(person, q);
            if (ids.Contains(expected) || DateTime.UtcNow > deadline)
            {
                return ids;
            }

            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }

    private async Task<List<Guid>> SearchUntilGoneAsync(string person, string q, Guid gone)
    {
        var deadline = DateTime.UtcNow + IndexingTimeout;
        while (true)
        {
            var ids = await SearchAsync(person, q);
            if (!ids.Contains(gone) || DateTime.UtcNow > deadline)
            {
                return ids;
            }

            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }

    private async Task SearchUntilCountAsync(string person, string q, int count)
    {
        var deadline = DateTime.UtcNow + IndexingTimeout;
        while ((await GetJsonAsync($"/api/v1/guides?q={Uri.EscapeDataString(q)}&pageSize=1", person)).GetProperty("total").GetInt32() < count)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, $"{count} guides matching '{q}' should be indexed");
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }

    private static List<Guid> Ids(JsonElement body) =>
        [.. body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];

    /// <summary>NFR-03 (ADR 0080): where the next page starts; null on the last page.</summary>
    private static string? NextCursor(JsonElement body) =>
        body.TryGetProperty("nextCursor", out var cursor) && cursor.ValueKind == JsonValueKind.String ? cursor.GetString() : null;
}
