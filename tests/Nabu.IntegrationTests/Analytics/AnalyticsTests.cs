using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Analytics;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Core.Events;
using Nabu.Infrastructure.Analytics;
using Nabu.Infrastructure.Events;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Pages;

namespace Nabu.IntegrationTests.Analytics;

/// <summary>
/// Workspace "Reads": Olive (Owner), Ed (Editor, owns <see cref="Guide"/>), Eve (Editor, can edit it), Vic (Viewer, can
/// read it), Nia (Editor, no share); workspace "Elsewhere": Mallory. Every browser says it is a browser, as readers'
/// do; the clock is the test's.
/// </summary>
public sealed class AnalyticsFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Workspace = "Reads";
    public const string Olive = "olive@reads.example";
    public const string Ed = "ed@reads.example";
    public const string Eve = "eve@reads.example";
    public const string Vic = "vic@reads.example";
    public const string Nia = "nia@reads.example";
    public const string Mallory = "mallory@elsewhere.example";
    public const string UserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36";

    private readonly Dictionary<string, TestBrowser> _browsers = [];

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2027, 3, 10, 9, 0, 0, TimeSpan.Zero));

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public SeededGuide Guide { get; private set; } = null!;

    public TestBrowser Browser(string email) => _browsers[email];

    /// <summary>A browser nobody is signed in to, that says it is one.</summary>
    public TestBrowser Anonymous() => Reader(new TestBrowser(Factory));

    public async ValueTask InitializeAsync()
    {
        Factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(Clock));
        var owner = new TestBrowser(Factory);
        await owner.SetupOwnerAsync(Factory, Olive, Workspace);
        _browsers[Olive] = Reader(owner);
        _browsers[Ed] = Reader(await owner.AddMemberAsync(Factory, Ed, WorkspaceRole.Editor));
        _browsers[Eve] = Reader(await owner.AddMemberAsync(Factory, Eve, WorkspaceRole.Editor));
        _browsers[Vic] = Reader(await owner.AddMemberAsync(Factory, Vic, WorkspaceRole.Viewer));
        _browsers[Nia] = Reader(await owner.AddMemberAsync(Factory, Nia, WorkspaceRole.Editor));
        await Factory.CreateOwnerOfNewWorkspaceAsync(Mallory, "Elsewhere");
        var mallory = Reader(new TestBrowser(Factory));
        (await mallory.SignInAsync(Mallory)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        _browsers[Mallory] = mallory;

        Guide = await Factory.CreateGuideAsync(Ed, "Booking a meeting room");
        await Factory.ShareAsync(Guide.Id, Eve, SharePermission.Edit);
        await Factory.ShareAsync(Guide.Id, Vic, SharePermission.View);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        await Factory.DisposeAsync();
    }

    private static TestBrowser Reader(TestBrowser browser)
    {
        browser.Client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return browser;
    }
}

/// <summary>
/// ANL-01, ANL-02, ANL-03 and ANL-06 (ADR 0063; pages as guides, ADR 0074): readings are counted as people read;
/// repeats, robots, prefetches and the guide's owner are not; who read a guide is shown only where the workspace names readers, and only to the people
/// who manage it; the privacy setting takes effect on what was recorded before; the reports, the library's order, the
/// clean-up and people's data follow.
/// </summary>
public sealed class AnalyticsTests(AnalyticsFixture app) : IClassFixture<AnalyticsFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_reader_counts_once_within_half_an_hour_and_the_owner_never()
    {
        var guide = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Ordering stationery");
        await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Vic, SharePermission.View);
        await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Eve, SharePermission.Edit);

        await ReadAsync(AnalyticsFixture.Vic, guide.Id);
        await ReadAsync(AnalyticsFixture.Vic, guide.Id);
        await ReadAsync(AnalyticsFixture.Ed, guide.Id);
        await ReadAsync(AnalyticsFixture.Eve, guide.Id);
        (await CountsAsync(guide.Id)).Should().Be((2, 2, 2L), "Vic twice in a row counts once, and Ed owns it");

        app.Clock.Advance(ViewRecorder.RepeatWindow + TimeSpan.FromMinutes(1));
        await ReadAsync(AnalyticsFixture.Vic, guide.Id);
        (await CountsAsync(guide.Id)).Should().Be((3, 2, 3L), "a reading after half an hour counts, but Vic is still one viewer that day");

        app.Clock.Advance(TimeSpan.FromDays(1));
        await ReadAsync(AnalyticsFixture.Vic, guide.Id);
        var days = await GuideData.QueryAsync(app.Factory, db => db.GuideViewDays.Where(d => d.GuideId == guide.Id).OrderBy(d => d.Day).ToListAsync(Ct));
        days.Select(d => (d.Views, d.Visitors)).Should().Equal((3, 2), (1, 1));
        var hashes = await GuideData.QueryAsync(app.Factory, db => db.GuideViews.Where(v => v.GuideId == guide.Id).Select(v => v.VisitorHash).ToListAsync(Ct));
        hashes.Should().AllSatisfy(h => h.Should().HaveCount(16));
        hashes.Select(Convert.ToHexString).Distinct().Should().HaveCount(3, "Vic on another day cannot be told from someone else");
    }

    [Fact]
    public async Task Robots_previews_prefetches_and_head_requests_are_not_counted()
    {
        var guide = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Booking leave");
        await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Vic, SharePermission.View);
        var vic = app.Browser(AnalyticsFixture.Vic);

        foreach (var (header, value) in new[] { ("Sec-Purpose", "prefetch;prerender"), ("Purpose", "prefetch"), ("X-Moz", "prefetch") })
        {
            using var prefetch = new HttpRequestMessage(HttpMethod.Get, $"/guides/{guide.Id}");
            prefetch.Headers.Add(header, value);
            (await vic.Client.SendAsync(prefetch, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var head = new HttpRequestMessage(HttpMethod.Head, $"/guides/{guide.Id}"))
        {
            await vic.Client.SendAsync(head, Ct);
        }

        foreach (var robot in new[] { "Slackbot-LinkExpanding 1.0 (+https://api.slack.com/robots)", "Mozilla/5.0 (Windows NT 6.1; WOW64) SkypeUriPreview Preview/0.5", "curl/8.5.0", "Googlebot/2.1" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/guides/{guide.Id}");
            request.Headers.UserAgent.Clear();
            request.Headers.TryAddWithoutValidation("User-Agent", robot);
            (await vic.Client.SendAsync(request, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await CountsAsync(guide.Id)).Should().Be((0, 0, 0L));
        (await ReadingMessagesAsync(guide.Id)).Should().BeEmpty("ADR 0080: nothing that is not counted reaches the outbox");
        ViewRecorder.IsRobot(AnalyticsFixture.UserAgent).Should().BeFalse();
    }

    [Fact]
    public async Task Readings_through_a_link_and_an_embed_are_counted_and_name_only_the_workspaces_own_people()
    {
        await SetModeAsync(AnalyticsMode.Named);
        try
        {
            var guide = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Visiting the office");
            var made = await app.Browser(AnalyticsFixture.Ed).SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" });
            made.IsSuccessStatusCode.Should().BeTrue(await made.Content.ReadAsStringAsync(Ct));
            var link = await made.Content.ReadFromJsonAsync<JsonElement>(Ct);
            var page = new Uri(link.GetProperty("url").GetString()!).PathAndQuery;
            var embed = new Uri(link.GetProperty("embedUrl").GetString()!).PathAndQuery;

            using (var visitor = app.Anonymous())
            {
                (await ReadThroughAsync(visitor, page)).StatusCode.Should().Be(HttpStatusCode.OK);
                (await ReadThroughAsync(visitor, embed)).StatusCode.Should().Be(HttpStatusCode.OK, "the same visitor again within half an hour counts once");
            }

            using (var intranet = new TestBrowser(app.Factory))
            {
                // Another visitor, through the guide shown in another site.
                intranet.Client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0");
                (await ReadThroughAsync(intranet, embed)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            (await ReadThroughAsync(app.Browser(AnalyticsFixture.Mallory), page)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await ReadThroughAsync(app.Browser(AnalyticsFixture.Nia), page)).StatusCode.Should().Be(HttpStatusCode.OK);

            var views = await GuideData.QueryAsync(app.Factory, db => db.GuideViews.Where(v => v.GuideId == guide.Id).OrderBy(v => v.Id).ToListAsync(Ct));
            views.Select(v => v.Source).Should().Equal(ViewSource.ShareLink, ViewSource.Embed, ViewSource.ShareLink, ViewSource.ShareLink);
            var nia = await app.Factory.UserIdAsync(AnalyticsFixture.Nia);
            views.Select(v => v.UserId).Should().Equal(new Guid?[] { null, null, null, nia }, "someone from another workspace is never named here");
        }
        finally
        {
            await SetModeAsync(AnalyticsMode.Anonymous);
        }
    }

    [Fact]
    public async Task Editors_see_how_often_a_guide_is_read_and_its_managers_who_read_it_where_readers_are_named()
    {
        await SetModeAsync(AnalyticsMode.Named);
        try
        {
            var guide = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Claiming travel");
            await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Vic, SharePermission.View);
            await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Eve, SharePermission.Edit);
            await ReadAsync(AnalyticsFixture.Vic, guide.Id);
            await ReadAsync(AnalyticsFixture.Eve, guide.Id);

            // The owner manages it: figures, the chart's table and the readers.
            var page = await app.Browser(AnalyticsFixture.Ed).OpenAsync($"/guides/{guide.Id}/analytics");
            page.QuerySelector("#views-period")!.TextContent.Should().Be("2");
            page.QuerySelector("#visitors-period")!.TextContent.Should().Be("2");
            page.QuerySelector("#views-total")!.TextContent.Should().Be("2");
            page.QuerySelector("#views-chart")!.GetAttribute("aria-label").Should().Contain("2 in all");
            page.QuerySelectorAll("#views-table tbody tr").Should().HaveCount(30, "every day of the period, today first");
            page.QuerySelectorAll("#readers tbody tr td:first-child").Select(c => c.TextContent).Should().BeEquivalentTo("eve", "vic");
            page.QuerySelectorAll("#analytics-periods a").Select(a => a.GetAttribute("href")).Should().Equal("?days=7", "?days=30", "?days=90");
            (await app.Browser(AnalyticsFixture.Ed).OpenAsync($"/guides/{guide.Id}/analytics?days=7")).QuerySelectorAll("#views-table tbody tr").Should().HaveCount(7);

            // Eve can edit it: the figures, but nobody's name.
            var eve = await app.Browser(AnalyticsFixture.Eve).OpenAsync($"/guides/{guide.Id}/analytics");
            eve.QuerySelector("#views-period")!.TextContent.Should().Be("2");
            eve.QuerySelector("#readers").Should().BeNull();

            // A reader gets no report; someone without access does not learn the guide exists.
            (await app.Browser(AnalyticsFixture.Vic).GetAsync($"/guides/{guide.Id}/analytics")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await app.Browser(AnalyticsFixture.Nia).GetAsync($"/guides/{guide.Id}/analytics")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await app.Browser(AnalyticsFixture.Vic).OpenAsync($"/guides/{guide.Id}")).QuerySelector("#guide-analytics").Should().BeNull();
            (await app.Browser(AnalyticsFixture.Eve).OpenAsync($"/guides/{guide.Id}")).QuerySelector("#guide-analytics").Should().NotBeNull();

            // The API says the same.
            var owner = await app.Browser(AnalyticsFixture.Ed).GetAsync($"/api/v1/guides/{guide.Id}/analytics?days=7");
            owner.Headers.CacheControl!.NoStore.Should().BeTrue();
            var report = await owner.Content.ReadFromJsonAsync<JsonElement>(Ct);
            report.GetProperty("mode").GetString().Should().Be("Named");
            report.GetProperty("days").GetInt32().Should().Be(7);
            report.GetProperty("views").GetInt32().Should().Be(2);
            report.GetProperty("uniqueViewers").GetInt32().Should().Be(2);
            report.GetProperty("perDay").GetArrayLength().Should().Be(7);
            report.GetProperty("readers").EnumerateArray().Select(r => r.GetProperty("name").GetString()).Should().BeEquivalentTo("eve", "vic");
            var edited = await (await app.Browser(AnalyticsFixture.Eve).GetAsync($"/api/v1/guides/{guide.Id}/analytics")).Content.ReadFromJsonAsync<JsonElement>(Ct);
            edited.GetProperty("readers").ValueKind.Should().Be(JsonValueKind.Null);
            (await app.Browser(AnalyticsFixture.Vic).GetAsync($"/api/v1/guides/{guide.Id}/analytics")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            await SetModeAsync(AnalyticsMode.Anonymous);
        }
    }

    [Fact]
    public async Task Anonymous_analytics_take_names_off_what_was_recorded_and_off_deletes_it_but_keeps_the_counts()
    {
        var guide = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Changing a password");
        await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Vic, SharePermission.View);
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var since = app.Clock.GetUtcNow().UtcDateTime;
        await SetModeAsync(AnalyticsMode.Named);
        await ReadAsync(AnalyticsFixture.Vic, guide.Id);
        (await GuideData.QueryAsync(app.Factory, db => db.GuideViews.CountAsync(v => v.GuideId == guide.Id && v.UserId != null, Ct))).Should().Be(1);

        await SetModeAsync(AnalyticsMode.Anonymous);
        (await GuideData.QueryAsync(app.Factory, db => db.GuideViews.CountAsync(v => v.GuideId == guide.Id && v.UserId != null, Ct))).Should().Be(0);
        (await GuideData.QueryAsync(app.Factory, db => db.GuideViews.CountAsync(v => v.GuideId == guide.Id, Ct))).Should().Be(1);
        (await app.Browser(AnalyticsFixture.Ed).OpenAsync($"/guides/{guide.Id}/analytics")).QuerySelector("#readers-anonymous").Should().NotBeNull();

        try
        {
            await SetModeAsync(AnalyticsMode.Off);
            (await GuideData.QueryAsync(app.Factory, db => db.GuideViews.CountAsync(v => v.GuideId == guide.Id, Ct))).Should().Be(0);
            (await CountsAsync(guide.Id)).Should().Be((1, 1, 1L), "the counts stay");
            app.Clock.Advance(TimeSpan.FromHours(1));
            await ReadAsync(AnalyticsFixture.Vic, guide.Id);
            (await CountsAsync(guide.Id)).Should().Be((1, 1, 1L), "nothing new is recorded");
            (await app.Browser(AnalyticsFixture.Ed).OpenAsync($"/guides/{guide.Id}/analytics")).QuerySelector("#analytics-off").Should().NotBeNull();
        }
        finally
        {
            await SetModeAsync(AnalyticsMode.Anonymous);
        }

        var changes = await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AsNoTracking()
            .Where(m => m.Type == "workspace.settings_changed" && m.OccurredUtc >= since).Select(m => m.PayloadJson).ToListAsync(Ct));
        changes.Select(c => JsonDocument.Parse(c).RootElement.GetProperty("changes").GetProperty("analytics").GetString())
            .Should().BeEquivalentTo(["named", "anonymous", "off", "anonymous"], "each change is recorded with the new setting");
    }

    [Fact]
    public async Task Admins_see_the_most_and_least_read_guides_and_the_library_orders_by_views()
    {
        var popular = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Popular guide");
        var unread = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Unread guide");
        await app.Factory.ShareAsync(popular.Id, AnalyticsFixture.Vic, SharePermission.View);
        await app.Factory.ShareAsync(popular.Id, AnalyticsFixture.Eve, SharePermission.View);
        await ReadAsync(AnalyticsFixture.Vic, popular.Id);
        await ReadAsync(AnalyticsFixture.Eve, popular.Id);
        await ReadAsync(AnalyticsFixture.Olive, popular.Id);

        var page = await app.Browser(AnalyticsFixture.Olive).OpenAsync("/w/reads/analytics");
        page.QuerySelectorAll("#most-viewed tbody tr td a").Select(a => a.TextContent).Should().Contain("Popular guide").And.NotContain("Unread guide");
        page.QuerySelectorAll("#most-viewed tbody tr td:nth-child(2)").Select(c => int.Parse(c.TextContent, System.Globalization.CultureInfo.InvariantCulture))
            .Should().BeInDescendingOrder("the most read first");
        var least = page.QuerySelectorAll("#least-viewed tbody tr td a").Select(a => a.TextContent).ToList();
        least.Should().Contain("Unread guide");
        if (least.Contains("Popular guide"))
        {
            least.IndexOf("Unread guide").Should().BeLessThan(least.IndexOf("Popular guide"), "with fewer than ten guides, every guide is listed, the least read first");
        }

        page.QuerySelectorAll("#least-viewed tbody tr td:nth-child(2)").Select(c => int.Parse(c.TextContent, System.Globalization.CultureInfo.InvariantCulture))
            .Should().BeInAscendingOrder("the least read first");
        int.Parse(page.QuerySelector("#views-period")!.TextContent.Replace(",", string.Empty, StringComparison.Ordinal), System.Globalization.CultureInfo.InvariantCulture).Should().BeGreaterThanOrEqualTo(3);
        page.QuerySelector("#admin-menu a[href='/w/reads/analytics']").Should().NotBeNull();
        TestBrowser.Location(await app.Browser(AnalyticsFixture.Eve).GetAsync("/w/reads/analytics")).Should().StartWith("/Account/AccessDenied");

        // LIB-06: the library's "most viewed" order.
        var list = await (await app.Browser(AnalyticsFixture.Ed).GetAsync("/api/v1/guides?sort=mostviewed&pageSize=100")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var titles = list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()).ToList();
        titles.IndexOf("Popular guide").Should().BeLessThan(titles.IndexOf("Unread guide"));
        (await app.Browser(AnalyticsFixture.Ed).OpenAsync("/w/reads?sort=mostviewed")).QuerySelector("#library-sort option[value='mostviewed']")!.HasAttribute("selected").Should().BeTrue();
        _ = unread;
    }

    [Fact]
    public async Task Old_readings_and_past_salts_are_deleted_and_people_get_and_lose_their_own()
    {
        await SetModeAsync(AnalyticsMode.Named);
        try
        {
            var guide = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Using the printer");
            await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Vic, SharePermission.View);
            await ReadAsync(AnalyticsFixture.Vic, guide.Id);
            var vic = await app.Factory.UserIdAsync(AnalyticsFixture.Vic);
            var workspace = await app.Factory.WorkspaceIdAsync(AnalyticsFixture.Workspace);
            var now = app.Clock.GetUtcNow().UtcDateTime;
            await GuideData.ExecuteAsync(app.Factory, async db =>
            {
                db.GuideViews.Add(new GuideView { GuideId = guide.Id, WorkspaceId = workspace, ViewedUtc = now.AddDays(-91), VisitorHash = new byte[16], UserId = vic, Source = ViewSource.Viewer });
                db.AnalyticsSalts.Add(new AnalyticsSalt { Day = DateOnly.FromDateTime(now).AddDays(-2), Salt = new byte[32] });
                await db.SaveChangesAsync(Ct);
            });

            // ADM-09: Vic's data holds the guides he read while readers are named.
            await using (var scope = app.Factory.Services.CreateAsyncScope())
            {
                using var output = new MemoryStream();
                await scope.ServiceProvider.GetRequiredService<PersonalDataService>().ExportAsync(vic, output, Ct);
                using var data = PersonalDataExport.Json(output.ToArray());
                var read = data.RootElement.GetProperty("guidesRead").EnumerateArray().Select(r => r.GetProperty("guideId").GetGuid()).ToList();
                read.Should().Contain(guide.Id);
            }

            await using (var scope = app.Factory.Services.CreateAsyncScope())
            {
                foreach (var task in scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<AnalyticsCleanupTask>())
                {
                    await task.RunAsync(Ct);
                }
            }

            (await GuideData.QueryAsync(app.Factory, db => db.GuideViews.CountAsync(v => v.GuideId == guide.Id, Ct))).Should().Be(1, "the reading older than 90 days is deleted");
            (await GuideData.QueryAsync(app.Factory, db => db.AnalyticsSalts.Select(s => s.Day).ToListAsync(Ct))).Should().Equal(DateOnly.FromDateTime(now));
        }
        finally
        {
            await SetModeAsync(AnalyticsMode.Anonymous);
        }
    }

    [Fact]
    public async Task Pages_are_counted_in_the_viewer_through_a_link_and_an_embed_and_reported_as_guides_ADR_0074()
    {
        await SetModeAsync(AnalyticsMode.Named);
        try
        {
            var pageId = await SharedPageAsync("Parking at the office");
            await ReadPageAsync(AnalyticsFixture.Vic, pageId);
            await ReadPageAsync(AnalyticsFixture.Vic, pageId);
            await ReadPageAsync(AnalyticsFixture.Ed, pageId);
            await ReadPageAsync(AnalyticsFixture.Eve, pageId);
            (await PageCountsAsync(pageId)).Should().Be((2, 2, 2L), "Vic twice in a row counts once, and Ed owns it");

            // ANL-01: through its link and inside another site, as a guide.
            var made = await app.Browser(AnalyticsFixture.Ed).SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{pageId}/link", new { access = "Anyone" });
            made.IsSuccessStatusCode.Should().BeTrue(await made.Content.ReadAsStringAsync(Ct));
            var link = await made.Content.ReadFromJsonAsync<JsonElement>(Ct);
            var shared = new Uri(link.GetProperty("url").GetString()!).PathAndQuery;
            var embed = new Uri(link.GetProperty("embedUrl").GetString()!).PathAndQuery;
            using (var visitor = app.Anonymous())
            {
                (await ReadThroughAsync(visitor, shared)).StatusCode.Should().Be(HttpStatusCode.OK);
                (await ReadThroughAsync(visitor, embed)).StatusCode.Should().Be(HttpStatusCode.OK, "the same visitor again within half an hour counts once");
            }

            using (var intranet = new TestBrowser(app.Factory))
            {
                intranet.Client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0");
                (await ReadThroughAsync(intranet, embed)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            (await ReadThroughAsync(app.Browser(AnalyticsFixture.Mallory), shared)).StatusCode.Should().Be(HttpStatusCode.OK);
            using (var preview = new TestBrowser(app.Factory))
            {
                preview.Client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Slackbot-LinkExpanding 1.0 (+https://api.slack.com/robots)");
                (await ReadThroughAsync(preview, shared)).StatusCode.Should().Be(HttpStatusCode.OK, "a link preview is shown the page, and not counted");
            }

            var views = await GuideData.QueryAsync(app.Factory, db => db.PageViews.Where(v => v.PageId == pageId).OrderBy(v => v.Id).ToListAsync(Ct));
            views.Select(v => v.Source).Should().Equal(ViewSource.Viewer, ViewSource.Viewer, ViewSource.ShareLink, ViewSource.Embed, ViewSource.ShareLink);
            var (vic, eve) = (await app.Factory.UserIdAsync(AnalyticsFixture.Vic), await app.Factory.UserIdAsync(AnalyticsFixture.Eve));
            views.Select(v => v.UserId).Should().Equal(new Guid?[] { vic, eve, null, null, null }, "visitors and someone from another workspace are never named");
            (await GuideData.QueryAsync(app.Factory, db => db.GuideViews.CountAsync(v => v.GuideId == pageId, Ct))).Should().Be(0, "a page's readings are its own");

            // ANL-01 and ANL-02: the page's report, as a guide's: Ed manages it and sees who read it.
            var report = await app.Browser(AnalyticsFixture.Ed).OpenAsync($"/pages/{pageId}/analytics");
            report.QuerySelector("#views-period")!.TextContent.Should().Be("5");
            report.QuerySelector("#visitors-period")!.TextContent.Should().Be("5");
            report.QuerySelector("#views-total")!.TextContent.Should().Be("5");
            report.QuerySelector("h1")!.TextContent.Should().Contain("Parking at the office");
            report.QuerySelector($"a[href='/pages/{pageId}']").Should().NotBeNull("it leads back to the page");
            report.QuerySelectorAll("#views-table tbody tr").Should().HaveCount(30);
            report.QuerySelectorAll("#readers tbody tr td:first-child").Select(c => c.TextContent).Should().BeEquivalentTo("eve", "vic");
            var eveReport = await app.Browser(AnalyticsFixture.Eve).OpenAsync($"/pages/{pageId}/analytics?days=7");
            eveReport.QuerySelectorAll("#views-table tbody tr").Should().HaveCount(7);
            eveReport.QuerySelector("#readers").Should().BeNull("Eve can edit it but does not manage it");
            (await app.Browser(AnalyticsFixture.Vic).GetAsync($"/pages/{pageId}/analytics")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await app.Browser(AnalyticsFixture.Nia).GetAsync($"/pages/{pageId}/analytics")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await app.Browser(AnalyticsFixture.Vic).OpenAsync($"/pages/{pageId}")).QuerySelector("#page-analytics").Should().BeNull();
            (await app.Browser(AnalyticsFixture.Eve).OpenAsync($"/pages/{pageId}")).QuerySelector("#page-analytics")!.GetAttribute("href").Should().Be($"/pages/{pageId}/analytics");

            // The API says the same.
            var owner = await app.Browser(AnalyticsFixture.Ed).GetAsync($"/api/v1/pages/{pageId}/analytics?days=7");
            owner.Headers.CacheControl!.NoStore.Should().BeTrue();
            var api = await owner.Content.ReadFromJsonAsync<JsonElement>(Ct);
            (api.GetProperty("mode").GetString(), api.GetProperty("days").GetInt32(), api.GetProperty("views").GetInt32(), api.GetProperty("uniqueViewers").GetInt32())
                .Should().Be(("Named", 7, 5, 5));
            api.GetProperty("perDay").GetArrayLength().Should().Be(7);
            api.GetProperty("readers").EnumerateArray().Select(r => r.GetProperty("name").GetString()).Should().BeEquivalentTo("eve", "vic");
            (await (await app.Browser(AnalyticsFixture.Eve).GetAsync($"/api/v1/pages/{pageId}/analytics")).Content.ReadFromJsonAsync<JsonElement>(Ct))
                .GetProperty("readers").ValueKind.Should().Be(JsonValueKind.Null);
            (await app.Browser(AnalyticsFixture.Vic).GetAsync($"/api/v1/pages/{pageId}/analytics")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await app.Browser(AnalyticsFixture.Nia).GetAsync($"/api/v1/pages/{pageId}/analytics")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            // ANL-03: the workspace's report ranks pages with guides, and says which are pages.
            var workspace = await app.Browser(AnalyticsFixture.Olive).OpenAsync("/w/reads/analytics");
            int.Parse(workspace.QuerySelector("#pages-read")!.TextContent, System.Globalization.CultureInfo.InvariantCulture).Should().BeGreaterThanOrEqualTo(1);
            var ranked = workspace.QuerySelector($"#most-viewed a[href='/pages/{pageId}/analytics']");
            ranked!.TextContent.Should().Be("Parking at the office");
            ranked.ParentElement!.QuerySelector(".badge")!.TextContent.Should().Be("Page");
            workspace.QuerySelectorAll("#most-viewed tbody tr td:nth-child(2)").Select(c => int.Parse(c.TextContent, System.Globalization.CultureInfo.InvariantCulture))
                .Should().BeInDescendingOrder("guides and pages in one list, the most read first");

            // LIB-06: the page library's "most viewed" order.
            var unread = (await app.Browser(AnalyticsFixture.Ed).CreatePageAsync("Unread page")).Id();
            var list = await (await app.Browser(AnalyticsFixture.Ed).GetAsync("/api/v1/pages?sort=mostviewed")).Content.ReadFromJsonAsync<JsonElement>(Ct);
            var ids = list.EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
            ids.IndexOf(pageId).Should().BeLessThan(ids.IndexOf(unread));
        }
        finally
        {
            await SetModeAsync(AnalyticsMode.Anonymous);
        }
    }

    [Fact]
    public async Task The_privacy_setting_the_clean_up_and_peoples_data_cover_pages_ADR_0074()
    {
        var pageId = await SharedPageAsync("Recycling");
        await SetModeAsync(AnalyticsMode.Named);
        try
        {
            await ReadPageAsync(AnalyticsFixture.Vic, pageId);
            var vic = await app.Factory.UserIdAsync(AnalyticsFixture.Vic);
            var workspace = await app.Factory.WorkspaceIdAsync(AnalyticsFixture.Workspace);
            var now = app.Clock.GetUtcNow().UtcDateTime;
            await GuideData.ExecuteAsync(app.Factory, async db =>
            {
                db.PageViews.Add(new PageView { PageId = pageId, WorkspaceId = workspace, ViewedUtc = now.AddDays(-91), VisitorHash = new byte[16], UserId = vic, Source = ViewSource.Viewer });
                await db.SaveChangesAsync(Ct);
            });

            // ADM-09: Vic's data holds the pages he read while readers are named.
            await using (var scope = app.Factory.Services.CreateAsyncScope())
            {
                using var output = new MemoryStream();
                await scope.ServiceProvider.GetRequiredService<PersonalDataService>().ExportAsync(vic, output, Ct);
                using var data = PersonalDataExport.Json(output.ToArray());
                data.RootElement.GetProperty("pagesRead").EnumerateArray().Select(r => r.GetProperty("pageId").GetGuid())
                    .Should().Contain(pageId);
            }

            await using (var scope = app.Factory.Services.CreateAsyncScope())
            {
                foreach (var task in scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<AnalyticsCleanupTask>())
                {
                    await task.RunAsync(Ct);
                }
            }

            (await GuideData.QueryAsync(app.Factory, db => db.PageViews.CountAsync(v => v.PageId == pageId, Ct))).Should().Be(1, "the reading older than 90 days is deleted");

            // ANL-06: anonymous takes the names off what was recorded; off deletes it, and the counts stay.
            await SetModeAsync(AnalyticsMode.Anonymous);
            (await GuideData.QueryAsync(app.Factory, db => db.PageViews.CountAsync(v => v.PageId == pageId && v.UserId != null, Ct))).Should().Be(0);
            (await GuideData.QueryAsync(app.Factory, db => db.PageViews.CountAsync(v => v.PageId == pageId, Ct))).Should().Be(1);
            (await app.Browser(AnalyticsFixture.Ed).OpenAsync($"/pages/{pageId}/analytics")).QuerySelector("#readers-anonymous")!.TextContent
                .Should().Contain("pages");
            await SetModeAsync(AnalyticsMode.Off);
            (await GuideData.QueryAsync(app.Factory, db => db.PageViews.CountAsync(v => v.PageId == pageId, Ct))).Should().Be(0);
            (await PageCountsAsync(pageId)).Should().Be((1, 1, 1L), "the counts stay");
            app.Clock.Advance(TimeSpan.FromHours(1));
            await ReadPageAsync(AnalyticsFixture.Vic, pageId);
            (await PageCountsAsync(pageId)).Should().Be((1, 1, 1L), "nothing new is recorded");
            (await app.Browser(AnalyticsFixture.Ed).OpenAsync($"/pages/{pageId}/analytics")).QuerySelector("#analytics-off").Should().NotBeNull();
        }
        finally
        {
            await SetModeAsync(AnalyticsMode.Anonymous);
        }
    }

    [Fact]
    public async Task ANL01_readings_say_how_the_guide_was_shown_and_its_report_counts_each_way_ADR_0080()
    {
        var guide = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Setting up a phone");
        await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Vic, SharePermission.View);
        await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Eve, SharePermission.Edit);
        var made = await app.Browser(AnalyticsFixture.Ed).SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" });
        var link = await made.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var shared = new Uri(link.GetProperty("url").GetString()!).PathAndQuery;
        var embed = new Uri(link.GetProperty("embedUrl").GetString()!).PathAndQuery;

        // One step at a time in the viewer and in another site, all steps by default, the text only through the link.
        (await ReadThroughAsync(app.Browser(AnalyticsFixture.Vic), $"/guides/{guide.Id}?mode=steps")).StatusCode.Should().Be(HttpStatusCode.OK);
        await ReadAsync(AnalyticsFixture.Eve, guide.Id);
        using (var visitor = app.Anonymous())
        {
            (await ReadThroughAsync(visitor, shared + "?mode=text")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var intranet = new TestBrowser(app.Factory))
        {
            intranet.Client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0");
            (await ReadThroughAsync(intranet, embed + "?mode=steps")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var views = await GuideData.QueryAsync(app.Factory, db => db.GuideViews.Where(v => v.GuideId == guide.Id).OrderBy(v => v.Id).ToListAsync(Ct));
        views.Select(v => (v.Source, v.Mode)).Should().Equal(
            (ViewSource.Viewer, ViewerMode.Slideshow), (ViewSource.Viewer, ViewerMode.List), (ViewSource.ShareLink, ViewerMode.Text), (ViewSource.Embed, ViewerMode.Slideshow));

        // The guide's report and the API count each way, every way listed.
        var page = await app.Browser(AnalyticsFixture.Eve).OpenAsync($"/guides/{guide.Id}/analytics");
        page.QuerySelectorAll("#viewer-modes tbody tr").Select(r => (r.GetAttribute("data-viewer-mode"), r.QuerySelector("td:first-child")!.TextContent, r.QuerySelector("td:last-child")!.TextContent))
            .Should().Equal(("List", "All steps", "1"), ("Slideshow", "Step by step", "2"), ("Text", "Text only", "1"));
        var report = await (await app.Browser(AnalyticsFixture.Ed).GetAsync($"/api/v1/guides/{guide.Id}/analytics?days=7")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        report.GetProperty("viewerModes").EnumerateArray().Select(m => (m.GetProperty("mode").GetString(), m.GetProperty("views").GetInt32()))
            .Should().Equal(("List", 1), ("Slideshow", 2), ("Text", 1));

        // A page has no modes.
        var pageId = await SharedPageAsync("Phone numbers");
        var pageReport = await (await app.Browser(AnalyticsFixture.Ed).GetAsync($"/api/v1/pages/{pageId}/analytics")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        pageReport.GetProperty("viewerModes").ValueKind.Should().Be(JsonValueKind.Null);
        (await app.Browser(AnalyticsFixture.Ed).OpenAsync($"/pages/{pageId}/analytics")).QuerySelector("#viewer-modes").Should().BeNull();
    }

    [Fact]
    public async Task ANL06_a_reading_is_one_outbox_row_with_nothing_about_the_request_counted_once_under_the_mode_it_is_delivered_in_ADR_0080()
    {
        var guide = await app.Factory.CreateGuideAsync(AnalyticsFixture.Ed, "Finding a desk");
        await app.Factory.ShareAsync(guide.Id, AnalyticsFixture.Vic, SharePermission.View);
        var vic = await app.Factory.UserIdAsync(AnalyticsFixture.Vic);
        await app.Factory.RunJobsAsync();

        // Anonymous: one small row, without who read it, their address or their browser; nothing counted until delivered.
        (await app.Browser(AnalyticsFixture.Vic).GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var message = (await ReadingMessagesAsync(guide.Id)).Should().ContainSingle().Subject;
        (message.ActorUserId, message.ClientIp, message.UserAgent, message.DispatchedUtc).Should().Be(((Guid?)null, (string?)null, (string?)null, (DateTime?)null));
        message.PayloadJson.Should().NotContain(vic.ToString()).And.NotContain("Mozilla").And.NotContain("readerUserId");
        (await GuideData.QueryAsync(app.Factory, db => db.GuideViewDays.CountAsync(d => d.GuideId == guide.Id, Ct))).Should().Be(0, "the request writes nothing else");

        // Two readings raised before either is delivered count once; so does one message delivered twice.
        (await app.Browser(AnalyticsFixture.Vic).GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadingMessagesAsync(guide.Id)).Should().HaveCount(2);
        (await CountsAsync(guide.Id)).Should().Be((1, 1, 1L));
        var reading = await GuideData.QueryAsync(app.Factory, db => db.GuideViews.SingleAsync(v => v.GuideId == guide.Id, Ct));
        reading.UserId.Should().BeNull();
        var messages = await ReadingMessagesAsync(guide.Id);
        messages.Should().OnlyContain(m => m.DispatchedUtc != null).And.ContainSingle(m => m.Id == reading.EventId, "the reading keeps its message's ID");
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var registry = scope.ServiceProvider.GetRequiredService<DomainEventRegistry>();
            var subscriber = scope.ServiceProvider.GetServices<IOutboxSubscriber>().OfType<AnalyticsSubscriber>().Single();
            foreach (var again in messages)
            {
                await subscriber.HandleAsync(new DeliveredEvent(again.Id, again.Type, registry.Deserialize(again.Type, again.PayloadJson), again.OccurredUtc, again.WorkspaceId, null, null, null), Ct);
            }
        }

        (await CountsAsync(guide.Id)).Should().Be((1, 1, 1L), "messages delivered again are counted once");

        // Named: the name goes in the event; a workspace that stops naming readers before it is delivered gets it
        // without, and what was counted leaves nothing behind in the outbox.
        await SetModeAsync(AnalyticsMode.Named);
        try
        {
            app.Clock.Advance(ViewRecorder.RepeatWindow + TimeSpan.FromMinutes(1));
            (await app.Browser(AnalyticsFixture.Vic).GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
            var named = (await ReadingMessagesAsync(guide.Id)).Single(m => m.DispatchedUtc is null);
            named.PayloadJson.Should().Contain(vic.ToString());
            (named.ActorUserId, named.ClientIp, named.UserAgent).Should().Be(((Guid?)null, (string?)null, (string?)null));
        }
        finally
        {
            await SetModeAsync(AnalyticsMode.Anonymous);
        }

        (await ReadingMessagesAsync(guide.Id)).Should().ContainSingle("the counted ones went when names were turned off")
            .Which.DispatchedUtc.Should().BeNull();
        (await CountsAsync(guide.Id)).Should().Be((2, 1, 2L));
        (await GuideData.QueryAsync(app.Factory, db => db.GuideViews.CountAsync(v => v.GuideId == guide.Id && v.UserId != null, Ct))).Should().Be(0, "it is counted as the workspace counts now");

        // The hourly clean-up takes counted readings out of the outbox; with analytics off, a reading raises nothing.
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            foreach (var task in scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<AnalyticsCleanupTask>())
            {
                await task.RunAsync(Ct);
            }
        }

        (await ReadingMessagesAsync(guide.Id)).Should().BeEmpty();
        await SetModeAsync(AnalyticsMode.Off);
        try
        {
            app.Clock.Advance(ViewRecorder.RepeatWindow + TimeSpan.FromMinutes(1));
            (await app.Browser(AnalyticsFixture.Vic).GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await ReadingMessagesAsync(guide.Id)).Should().BeEmpty("with analytics off nothing about a reading is kept anywhere");
        }
        finally
        {
            await SetModeAsync(AnalyticsMode.Anonymous);
        }
    }

    /// <summary>A page of Ed's that Eve may edit and Vic may read.</summary>
    private async Task<Guid> SharedPageAsync(string title)
    {
        var pageId = (await app.Browser(AnalyticsFixture.Ed).CreatePageAsync(title)).Id();
        var workspace = await app.Factory.WorkspaceIdAsync(AnalyticsFixture.Workspace);
        var ed = await app.Factory.UserIdAsync(AnalyticsFixture.Ed);
        await app.Factory.GrantAsync(workspace, ItemRef.Page(pageId), await app.Factory.UserIdAsync(AnalyticsFixture.Vic), AccessLevel.View, ed);
        await app.Factory.GrantAsync(workspace, ItemRef.Page(pageId), await app.Factory.UserIdAsync(AnalyticsFixture.Eve), AccessLevel.Edit, ed);
        return pageId;
    }

    private async Task ReadPageAsync(string email, Guid pageId) =>
        (await ReadThroughAsync(app.Browser(email), $"/pages/{pageId}")).StatusCode.Should().Be(HttpStatusCode.OK);

    /// <summary>Today's views and viewers of the page, and its views since it was first read.</summary>
    private async Task<(int Views, int Visitors, long Total)> PageCountsAsync(Guid pageId)
    {
        await app.Factory.RunJobsAsync();
        var today = DateOnly.FromDateTime(app.Clock.GetUtcNow().UtcDateTime);
        var day = await GuideData.QueryAsync(app.Factory, db => db.PageViewDays.Where(d => d.PageId == pageId && d.Day == today).Select(d => new { d.Views, d.Visitors }).SingleOrDefaultAsync(Ct));
        var total = await GuideData.QueryAsync(app.Factory, db => db.PageViewTotals.Where(t => t.PageId == pageId).Select(t => (long?)t.Views).SingleOrDefaultAsync(Ct));
        return (day?.Views ?? 0, day?.Visitors ?? 0, total ?? 0);
    }

    private async Task ReadAsync(string email, Guid guideId) =>
        (await ReadThroughAsync(app.Browser(email), $"/guides/{guideId}")).StatusCode.Should().Be(HttpStatusCode.OK);

    /// <summary>
    /// ADR 0080: opens <paramref name="url"/> as a reader would, then lets the outbox deliver what that raised, as the
    /// job worker does within seconds.
    /// </summary>
    private async Task<HttpResponseMessage> ReadThroughAsync(TestBrowser browser, string url)
    {
        var response = await browser.GetAsync(url);
        await app.Factory.RunJobsAsync();
        return response;
    }

    /// <summary>ADR 0080: the outbox messages of readings of the guide or page, oldest first.</summary>
    private Task<List<OutboxMessage>> ReadingMessagesAsync(Guid itemId)
    {
        var id = itemId.ToString();
        return GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AsNoTracking()
            .Where(m => m.Type == ItemViewed.Name && m.PayloadJson.Contains(id)).OrderBy(m => m.OccurredUtc).ThenBy(m => m.Id).ToListAsync(Ct));
    }

    /// <summary>Today's views and viewers of the guide, and its views since it was first read.</summary>
    private async Task<(int Views, int Visitors, long Total)> CountsAsync(Guid guideId)
    {
        await app.Factory.RunJobsAsync();
        var today = DateOnly.FromDateTime(app.Clock.GetUtcNow().UtcDateTime);
        var day = await GuideData.QueryAsync(app.Factory, db => db.GuideViewDays.Where(d => d.GuideId == guideId && d.Day == today).Select(d => new { d.Views, d.Visitors }).SingleOrDefaultAsync(Ct));
        var total = await GuideData.QueryAsync(app.Factory, db => db.GuideViewTotals.Where(t => t.GuideId == guideId).Select(t => (long?)t.Views).SingleOrDefaultAsync(Ct));
        return (day?.Views ?? 0, day?.Visitors ?? 0, total ?? 0);
    }

    /// <summary>ANL-06: Olive chooses on the settings page.</summary>
    private async Task SetModeAsync(AnalyticsMode mode)
    {
        var olive = app.Browser(AnalyticsFixture.Olive);
        await olive.OpenAsync("/w/reads/settings");
        var saved = await olive.SubmitAsync("#analytics-form", new Dictionary<string, string?> { ["AnalyticsMode"] = mode.ToString() });
        TestBrowser.Location(saved).Should().Be("/w/reads/settings#analytics");
        (await GuideData.QueryAsync(app.Factory, db => db.Workspaces.Where(w => w.Name == AnalyticsFixture.Workspace).Select(w => w.AnalyticsMode).SingleAsync(Ct))).Should().Be(mode);
    }
}
