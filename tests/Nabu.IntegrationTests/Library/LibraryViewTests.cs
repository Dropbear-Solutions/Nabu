using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Dom;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// LIB-03, LIB-05, LIB-06, LIB-07, LIB-10: the library's views (all guides, a folder, favourites), filters and order,
/// on the page and through the API. Finance (open) &gt; Payroll, and Board (Restricted), with guides of Olive (the
/// owner) and one of Ed's.
/// </summary>
public sealed class LibraryViewTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Olive = "owner@example.com";
    private const string Ed = "ed@example.com";
    private const string Vi = "vi@example.com";

    private NabuAppFactory _factory = null!;
    private Guid _workspace;
    private Guid _olive;
    private Guid _ed;
    private Folder _finance = null!;
    private Folder _payroll = null!;
    private Folder _board = null!;
    private Guid _financeTag;
    private readonly Dictionary<string, Guid> _guides = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        _olive = await _factory.CreateOwnerOfNewWorkspaceAsync(Olive, "Acme");
        _workspace = await _factory.WorkspaceIdAsync("Acme");
        _ed = await _factory.AddMemberAsync(_workspace, Ed, WorkspaceRole.Editor);
        await _factory.AddMemberAsync(_workspace, Vi, WorkspaceRole.Viewer);
        _finance = await _factory.CreateFolderAsync(_workspace, _olive, "Finance");
        _payroll = await _factory.CreateFolderAsync(_workspace, _olive, "Payroll", _finance);
        _board = await _factory.CreateFolderAsync(_workspace, _olive, "Board", restricted: true);

        var now = DateTime.UtcNow;
        await AddAsync("Apple expenses", Olive, _finance.Id, GuideStatus.Published, "expenses.example.com", created: now.AddDays(-3), updated: now.AddDays(-3));
        await AddAsync("Banana payroll", Olive, _payroll.Id, GuideStatus.InReview, "payroll.example.com", created: now.AddDays(-2), updated: now.AddDays(-1));
        await AddAsync("Cherry minutes", Olive, _board.Id, GuideStatus.Draft, null, created: now.AddDays(-1), updated: now.AddHours(-2));
        await AddAsync("Date archive", Olive, _finance.Id, GuideStatus.Archived, null, created: now.AddDays(-200), updated: now.AddDays(-100));
        await AddAsync("Eds notes", Ed, null, GuideStatus.Draft, null, created: now.AddHours(-1), updated: now.AddHours(-1));

        using var olive = await SignInAsync(Olive);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guides["Apple expenses"]}/tags", new { tags = new[] { "Finance" } })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guides["Banana payroll"]}/tags", new { tags = new[] { "HR" } })).StatusCode.Should().Be(HttpStatusCode.OK);
        _financeTag = await _factory.QueryAsync(db => db.Tags.Where(t => t.Name == "Finance").Select(t => t.Id).SingleAsync(Ct));
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Filters_narrow_the_library_and_archived_guides_stay_out_unless_asked_for()
    {
        using var olive = await SignInAsync(Olive);

        (await TitlesAsync(olive, "/")).Should().Equal("Eds notes", "Cherry minutes", "Banana payroll", "Apple expenses");
        (await TitlesAsync(olive, "/?status=archived")).Should().Equal("Date archive");
        (await TitlesAsync(olive, "/?status=all")).Should().HaveCount(5);
        (await TitlesAsync(olive, $"/?owner={_ed}")).Should().Equal("Eds notes");
        (await TitlesAsync(olive, $"/?tag={_financeTag}")).Should().Equal("Apple expenses");
        (await TitlesAsync(olive, "/?domain=payroll.example.com")).Should().Equal("Banana payroll");
        // The date range is whole days in the person's time zone (UTC here): from the first day, to the end of the last.
        var monthAgo = DateTime.UtcNow.AddDays(-30).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var twoDaysAgo = DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        (await TitlesAsync(olive, $"/?status=all&from={monthAgo}")).Should().NotContain("Date archive").And.HaveCount(4);
        (await TitlesAsync(olive, $"/?status=all&to={twoDaysAgo}")).Should().Equal("Apple expenses", "Date archive");
        (await TitlesAsync(olive, $"/?status=all&from={monthAgo}&to={twoDaysAgo}")).Should().Equal("Apple expenses");
        (await TitlesAsync(olive, $"/?owner={_olive}&status=published")).Should().Equal("Apple expenses");

        // The filters open when one is on, and offer what can be chosen.
        var page = await olive.OpenAsync($"/?tag={_financeTag}");
        page.QuerySelector("#library-filters")!.ClassList.Should().Contain("show");
        page.QuerySelector("#clear-filters")!.GetAttribute("href").Should().Be("/w/acme");
        page.QuerySelectorAll("#filter-tag option").Select(o => o.TextContent).Should().Equal("Any tag", "Finance", "HR");
        page.QuerySelectorAll("#filter-domain option").Select(o => o.TextContent).Should().Equal("Any app or site", "expenses.example.com", "payroll.example.com");
        page.QuerySelectorAll("#filter-owner option").Select(o => o.TextContent).Should().Equal("Anyone", "ed", "owner");
        (await olive.OpenAsync("/")).QuerySelector("#library-filters")!.ClassList.Should().NotContain("show");

        // The API filters the same way.
        var since = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-30).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        var api = await olive.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides?status=all&owner={_olive}&from={since}");
        api.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await api.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("title").GetString()).Should().BeEquivalentTo("Apple expenses", "Banana payroll", "Cherry minutes");
        items.Single(i => i.GetProperty("title").GetString() == "Apple expenses").GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Should().Equal("Finance");
        (await olive.SendJsonAsync(HttpMethod.Get, "/api/v1/guides?status=deleted")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LIB05_guides_from_the_desktop_recorder_are_filtered_by_their_app()
    {
        using var olive = await SignInAsync(Olive);
        (await olive.OpenAsync("/")).QuerySelector("#filter-app").Should().BeNull("there is no app to choose until a guide is recorded in one");

        var now = DateTime.UtcNow;
        await AddAsync("Saving a report", Olive, null, GuideStatus.Draft, null, created: now.AddMinutes(-3), updated: now.AddMinutes(-3));
        await AddAsync("Posting a journal", Olive, null, GuideStatus.Draft, null, created: now.AddMinutes(-2), updated: now.AddMinutes(-2));
        await GuideData.ExecuteAsync(_factory, db => db.Guides.Where(g => g.Id == _guides["Saving a report"]).ExecuteUpdateAsync(set => set.SetProperty(g => g.SourceApp, "Notepad"), Ct));
        await GuideData.ExecuteAsync(_factory, db => db.Guides.Where(g => g.Id == _guides["Posting a journal"]).ExecuteUpdateAsync(set => set.SetProperty(g => g.SourceApp, "Ledger Pro"), Ct));

        (await TitlesAsync(olive, "/?app=Notepad")).Should().Equal("Saving a report");
        (await TitlesAsync(olive, "/?app=Ledger%20Pro")).Should().Equal("Posting a journal");
        var page = await olive.OpenAsync("/?app=Notepad");
        page.QuerySelector("#library-filters")!.ClassList.Should().Contain("show");
        page.QuerySelectorAll("#filter-app option").Select(o => o.TextContent).Should().Equal("Any desktop app", "Ledger Pro", "Notepad");
        page.QuerySelector("#filter-app option[selected]")!.TextContent.Should().Be("Notepad");
        (await olive.OpenAsync($"/guides/{_guides["Saving a report"]}")).QuerySelector(".bi-window")!.ParentElement!.TextContent.Should().Be("Notepad");

        var api = await olive.SendJsonAsync(HttpMethod.Get, "/api/v1/guides?app=Notepad");
        api.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = (await api.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("title").GetString().Should().Be("Saving a report");
        item.GetProperty("sourceApp").GetString().Should().Be("Notepad");
        var guide = await olive.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_guides["Saving a report"]}");
        (await guide.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("sourceApp").GetString().Should().Be("Notepad");
    }

    [Fact]
    public async Task The_side_panel_finds_a_site_s_guides_by_host_name_or_by_page_address_with_that_page_s_guides_first()
    {
        // GUI-01 (ADR 0076): the browser extension sends the host name or the page's address, as the person chose in
        // its settings; the server works with either. Apple expenses has a step on https://expenses.example.com/.
        var now = DateTime.UtcNow;
        await AddAsync("Fig claims", Olive, _finance.Id, GuideStatus.Published, "expenses.example.com", created: now.AddDays(-5), updated: now.AddDays(-5));
        await GuideData.ExecuteAsync(_factory, db => db.Steps.Where(s => s.GuideId == _guides["Fig claims"] && s.PageUrl != null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.PageUrl, "https://expenses.example.com/claims?id=7#receipt"), Ct));
        using var olive = await SignInAsync(Olive);

        (await SiteAsync(olive, "site=expenses.example.com")).Should().Equal(("Apple expenses", false), ("Fig claims", false));
        (await SiteAsync(olive, "site=" + Uri.EscapeDataString("https://expenses.example.com/claims?id=99"))).Should().Equal(("Fig claims", true), ("Apple expenses", false));
        (await SiteAsync(olive, "site=" + Uri.EscapeDataString("https://EXPENSES.example.com"))).Should().Equal(("Apple expenses", true), ("Fig claims", false));
        (await SiteAsync(olive, "site=" + Uri.EscapeDataString("https://expenses.example.com/claims/new"))).Should().Equal(("Apple expenses", false), ("Fig claims", false));
        (await SiteAsync(olive, "sort=name&site=" + Uri.EscapeDataString("https://expenses.example.com/claims"))).Should().Equal(("Fig claims", true), ("Apple expenses", false));
        (await SiteAsync(olive, "site=" + Uri.EscapeDataString("https://payroll.example.com/claims"))).Should().Equal(("Banana payroll", false));

        // The extension also sends the host as domain, which servers that do not know site filter by.
        (await SiteAsync(olive, "domain=expenses.example.com&site=" + Uri.EscapeDataString("https://expenses.example.com/claims"))).Should().Equal(("Fig claims", true), ("Apple expenses", false));

        // A guide is on every site one of its steps was recorded on, not only the one it started on (a guide that signs
        // in on one site and works on another). The library's own filter stays the site a guide was recorded on.
        await GuideData.ExecuteAsync(_factory, db => db.Steps.Where(s => s.GuideId == _guides["Banana payroll"] && s.PageUrl != null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.PageUrl, "https://HR.example.com:8443/leave?id=3"), Ct));
        var hosts = await GuideData.QueryAsync(_factory, db => db.Steps.Where(s => s.GuideId == _guides["Banana payroll"] && s.PageUrl != null)
            .Select(s => new { s.PageUrl, s.PageHost }).ToListAsync(Ct));
        hosts.Should().NotBeEmpty().And.OnlyContain(h => h.PageHost == "hr.example.com" && h.PageHost == StepPageHost.Of(h.PageUrl));
        (await SiteAsync(olive, "site=hr.example.com")).Should().Equal(("Banana payroll", false));
        (await SiteAsync(olive, "domain=hr.example.com&site=hr.example.com")).Should().Equal(("Banana payroll", false));
        (await SiteAsync(olive, "site=" + Uri.EscapeDataString("https://hr.example.com:8443/leave"))).Should().Equal(("Banana payroll", true));
        (await SiteAsync(olive, "site=" + Uri.EscapeDataString("https://payroll.example.com/claims"))).Should().Equal(("Banana payroll", false));
        (await SiteAsync(olive, "domain=hr.example.com")).Should().BeEmpty();
        (await SiteAsync(olive, "site=example.com")).Should().BeEmpty("a host is matched whole");

        foreach (var bad in new[] { "*.example.com", "ftp://expenses.example.com/", "javascript:alert(1)", "https://user:pw@expenses.example.com/" })
        {
            (await olive.SendJsonAsync(HttpMethod.Get, "/api/v1/guides?site=" + Uri.EscapeDataString(bad))).StatusCode.Should().Be(HttpStatusCode.BadRequest, bad);
        }
    }

    [Fact]
    public async Task The_library_sorts_by_name_and_by_when_guides_were_made()
    {
        using var olive = await SignInAsync(Olive);

        (await TitlesAsync(olive, "/?sort=name")).Should().Equal("Apple expenses", "Banana payroll", "Cherry minutes", "Eds notes");
        (await TitlesAsync(olive, "/?sort=namedescending")).Should().Equal("Eds notes", "Cherry minutes", "Banana payroll", "Apple expenses");
        (await TitlesAsync(olive, "/?sort=created")).Should().Equal("Eds notes", "Cherry minutes", "Banana payroll", "Apple expenses");
        (await TitlesAsync(olive, "/?sort=createdoldest&status=all")).Should().Equal("Date archive", "Apple expenses", "Banana payroll", "Cherry minutes", "Eds notes");
        (await TitlesAsync(olive, "/?sort=oldest")).Should().Equal("Apple expenses", "Banana payroll", "Cherry minutes", "Eds notes");
        (await TitlesAsync(olive, "/?sort=sideways")).Should().HaveCount(4, "an unknown order on the page falls back to the newest first");
        (await olive.SendJsonAsync(HttpMethod.Get, "/api/v1/guides?sort=sideways")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_folder_shows_its_guides_and_folders_and_searching_it_covers_everything_below()
    {
        using var olive = await SignInAsync(Olive);
        var page = await olive.OpenAsync($"/?folder={_finance.Id}");
        page.QuerySelector("#library-heading")!.TextContent.Trim().Should().Be("Finance");
        page.QuerySelectorAll(".breadcrumb li").Select(li => li.TextContent.Trim()).Should().Equal("All guides", "Finance");
        Titles(page).Should().Equal("Apple expenses");
        page.QuerySelectorAll("#subfolder-list a").Select(a => a.TextContent.Trim()).Should().Equal("Payroll");
        (await TitlesWhenIndexedAsync(olive, $"/?folder={_finance.Id}&q=banana", "Banana payroll")).Should().Equal("Banana payroll");
        (await TitlesAsync(olive, $"/?folder={_finance.Id}&status=all")).Should().BeEquivalentTo("Apple expenses", "Banana payroll", "Date archive");

        var board = await olive.OpenAsync($"/?folder={_board.Id}");
        board.QuerySelector("#restricted-badge").Should().NotBeNull();
        Titles(board).Should().Equal("Cherry minutes");

        // People who cannot see a folder get 404 for it, and it is not in their tree.
        using var vi = await SignInAsync(Vi);
        (await vi.GetAsync($"/w/acme?folder={_board.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await vi.OpenAsync("/")).QuerySelectorAll("#folder-tree li").Select(li => li.QuerySelector("a")!.TextContent.Trim()).Should().Equal("Finance", "Payroll");
        var oliveTree = (await olive.OpenAsync("/")).QuerySelectorAll("#folder-tree a").Select(a => a.TextContent.Trim()).ToList();
        oliveTree.Should().Equal("Board (restricted)", "Finance", "Payroll", "ed's personal space");

        // A new manual guide goes into the open folder when the person may add to it.
        using var ed = await SignInAsync(Ed);
        await ed.OpenAsync($"/?folder={_finance.Id}");
        var created = await ed.SubmitAsync("form[action*='handler=NewGuide']");
        var id = Guid.Parse(TestBrowser.Location(created).Split('/')[2]);
        (await _factory.GuideRowAsync(id)).FolderId.Should().Be(_finance.Id);
        await ed.OpenAsync("/");
        await ed.PostAsync($"/w/acme?handler=NewGuide&folder={_board.Id}", new Dictionary<string, string?>());
        await ed.OpenAsync("/");
        ed.Messages().Should().Contain("You cannot add guides to this folder.");
    }

    [Fact]
    public async Task Favourites_are_a_view_of_their_own()
    {
        using var ed = await SignInAsync(Ed);
        (await ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guides["Apple expenses"]}/favourite")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        Titles(await ed.OpenAsync("/?view=favourites")).Should().Equal("Apple expenses");
        var all = await ed.OpenAsync("/");
        Star(all, "Apple expenses").GetAttribute("aria-pressed").Should().Be("true");
        Star(all, "Banana payroll").GetAttribute("aria-pressed").Should().Be("false");

        using var vi = await SignInAsync(Vi);
        var empty = await vi.OpenAsync("/?view=favourites");
        empty.QuerySelector("#library-empty")!.TextContent.Should().Contain("No favourites yet");
    }

    [Fact]
    public async Task Cards_show_tags_statuses_and_which_guides_can_be_dragged()
    {
        using var ed = await SignInAsync(Ed);
        var page = await ed.OpenAsync("/?status=all");

        Card(page, "Apple expenses").QuerySelectorAll(".guide-card-tags a").Select(a => (a.TextContent, a.GetAttribute("href"))).Should().Equal(("Finance", $"/w/acme?tag={_financeTag}"));
        Card(page, "Apple expenses").QuerySelector("[data-status]").Should().BeNull("Published needs no badge");
        Card(page, "Banana payroll").QuerySelector("[data-status]")!.TextContent.Should().Be("In review");
        Card(page, "Date archive").QuerySelector("[data-status]")!.TextContent.Should().Be("Archived");
        Card(page, "Apple expenses").GetAttribute("draggable").Should().Be("false", "Ed may only view it");
        Card(page, "Eds notes").GetAttribute("draggable").Should().Be("true", "Ed owns it");
        Card(page, "Eds notes").QuerySelector(".guide-select")!.GetAttribute("aria-label").Should().Be("Select Eds notes");
    }

    private async Task AddAsync(string title, string owner, Guid? folderId, GuideStatus status, string? domain, DateTime created, DateTime updated)
    {
        var guide = await _factory.CreateGuideAsync(owner, title, folderId);
        _guides[title] = guide.Id;
        await GuideData.ExecuteAsync(_factory, db => db.Guides.Where(g => g.Id == guide.Id).ExecuteUpdateAsync(set => set
            .SetProperty(g => g.Status, status)
            .SetProperty(g => g.SourceDomain, domain)
            .SetProperty(g => g.CreatedUtc, created)
            .SetProperty(g => g.UpdatedUtc, updated), Ct));

        // As a recorded guide is: its steps are on the site it was recorded on (GUI-01).
        await GuideData.ExecuteAsync(_factory, db => db.Steps.Where(s => s.GuideId == guide.Id && s.PageUrl != null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.PageUrl, domain == null ? null : $"https://{domain}/"), Ct));
    }

    private async Task<TestBrowser> SignInAsync(string email)
    {
        var browser = new TestBrowser(_factory);
        (await browser.SignInAsync(email)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        return browser;
    }

    private static async Task<List<string>> TitlesAsync(TestBrowser browser, string url) => Titles(await browser.OpenAsync(url));

    /// <summary>GUI-01: the guides the API lists for a site, in order, and whether each has a step on the page asked about.</summary>
    private static async Task<List<(string Title, bool OnPage)>> SiteAsync(TestBrowser browser, string query)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, "/api/v1/guides?" + query);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray()
            .Select(i => (i.GetProperty("title").GetString()!, i.GetProperty("onPage").GetBoolean()))];
    }

    /// <summary>Full-text indexing runs in the background: a search may find a new guide only after a moment.</summary>
    private static async Task<List<string>> TitlesWhenIndexedAsync(TestBrowser browser, string url, string expected)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var titles = await TitlesAsync(browser, url);
            if (titles.Contains(expected))
            {
                return titles;
            }

            await Task.Delay(500, Ct);
        }

        return await TitlesAsync(browser, url);
    }

    private static List<string> Titles(IHtmlDocument page) =>
        [.. page.QuerySelectorAll("#guide-list .card-title a").Select(a => a.TextContent.Trim())];

    private static AngleSharp.Dom.IElement Card(IHtmlDocument page, string title) =>
        page.QuerySelectorAll("#guide-list article").Single(a => a.QuerySelector(".card-title a")!.TextContent.Trim() == title);

    private static AngleSharp.Dom.IElement Star(IHtmlDocument page, string title) => Card(page, title).QuerySelector("button[data-favourite]")!;
}
