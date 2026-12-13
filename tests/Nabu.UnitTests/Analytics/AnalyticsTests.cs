using System.Globalization;
using Microsoft.AspNetCore.Http;
using Nabu.Core.Analytics;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Analytics;
using Nabu.Web.Analytics;
using Nabu.Web.Localization;
using Nabu.Web.Pages.Guides;

namespace Nabu.UnitTests.Analytics;

/// <summary>ANL-01 to ANL-06 (ADR 0063): telling readers apart, leaving robots out, and the shape of a report.</summary>
public sealed class AnalyticsTests
{
    private static readonly byte[] Today = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    private static readonly byte[] Tomorrow = [.. Enumerable.Range(2, 32).Select(i => (byte)i)];
    private static readonly Guid Workspace = Guid.Parse("0193d5b0-0000-7000-8000-00000000000a");
    private static readonly Guid OtherWorkspace = Guid.Parse("0193d5b0-0000-7000-8000-00000000000b");
    private static readonly Guid Reader = Guid.Parse("0193d5b0-0000-7000-8000-0000000000c1");

    [Fact]
    public void A_reader_has_one_hash_a_day_in_a_workspace_and_no_other()
    {
        var signedIn = ViewRecorder.VisitorHash(Today, Workspace, Reader, "10.0.0.1", "Firefox");

        signedIn.Should().HaveCount(16);
        ViewRecorder.VisitorHash(Today, Workspace, Reader, "192.168.1.9", "Chrome").Should().Equal(signedIn, "someone signed in is themselves wherever they read from");
        ViewRecorder.VisitorHash(Tomorrow, Workspace, Reader, "10.0.0.1", "Firefox").Should().NotEqual(signedIn, "another day, another salt");
        ViewRecorder.VisitorHash(Today, OtherWorkspace, Reader, "10.0.0.1", "Firefox").Should().NotEqual(signedIn, "another workspace cannot match its readers with this one's");

        var visitor = ViewRecorder.VisitorHash(Today, Workspace, null, "10.0.0.1", "Firefox");
        visitor.Should().NotEqual(signedIn);
        ViewRecorder.VisitorHash(Today, Workspace, null, "10.0.0.1", "Firefox").Should().Equal(visitor);
        ViewRecorder.VisitorHash(Today, Workspace, null, "10.0.0.2", "Firefox").Should().NotEqual(visitor);
        ViewRecorder.VisitorHash(Today, Workspace, null, "10.0.0.1", "Chrome").Should().NotEqual(visitor);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")]
    [InlineData("Mozilla/5.0 (compatible; bingbot/2.0; +http://www.bing.com/bingbot.htm)")]
    [InlineData("Slackbot-LinkExpanding 1.0 (+https://api.slack.com/robots)")]
    [InlineData("Mozilla/5.0 (Windows NT 6.1; WOW64) SkypeUriPreview Preview/0.5 skype-url-preview@microsoft.com")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_10_1) AppleWebKit/600.2.5 (KHTML, like Gecko) Version/8.0.2 Safari/600.2.5 (Applebot/0.1)")]
    [InlineData("facebookexternalhit/1.1")]
    [InlineData("WhatsApp/2.23.20.0")]
    [InlineData("TelegramBot (like TwitterBot)")]
    [InlineData("curl/8.5.0")]
    [InlineData("python-requests/2.32.3")]
    [InlineData("Go-http-client/2.0")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Robots_and_link_previews_are_not_readers(string? userAgent) =>
        ViewRecorder.IsRobot(userAgent).Should().BeTrue();

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36 Edg/140.0.0.0")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.5 Mobile/15E148 Safari/604.1")]
    [InlineData("Mozilla/5.0 (Linux; Android 15; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Mobile Safari/537.36")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/140.0.0.0 Safari/537.36")]
    public void Browsers_are_readers(string userAgent) =>
        ViewRecorder.IsRobot(userAgent).Should().BeFalse();

    [Fact]
    public void Only_a_page_someone_opens_is_a_reading()
    {
        var guide = new Guide { WorkspaceId = Workspace, OwnerId = Guid.CreateVersion7() };

        var read = ViewRequests.From(Request("GET"), guide, Reader, ViewSource.Viewer, GuideMode.Scroll);
        read.Should().NotBeNull();
        read!.Prefetch.Should().BeFalse();
        (read.Item, read.WorkspaceId, read.OwnerId, read.UserId, read.Source, read.Address, read.UserAgent)
            .Should().Be((ItemRef.Guide(guide.Id), Workspace, guide.OwnerId, Reader, ViewSource.Viewer, "203.0.113.7", "Firefox"));

        // ANL-01 (ADR 0080): and how the guide was shown.
        read.Mode.Should().Be(ViewerMode.List);
        ViewRequests.From(Request("GET"), guide, Reader, ViewSource.ShareLink, GuideMode.Steps)!.Mode.Should().Be(ViewerMode.Slideshow);
        ViewRequests.From(Request("GET"), guide, null, ViewSource.Embed, GuideMode.Text)!.Mode.Should().Be(ViewerMode.Text);

        // ADR 0074: a page is read as a guide is.
        var page = new Nabu.Core.Pages.Page { WorkspaceId = Workspace, OwnerId = Guid.CreateVersion7() };
        var readPage = ViewRequests.From(Request("GET"), page, Reader, ViewSource.ShareLink);
        (readPage!.Item, readPage.WorkspaceId, readPage.OwnerId, readPage.Source).Should().Be((ItemRef.Page(page.Id), Workspace, page.OwnerId, ViewSource.ShareLink));
        readPage.Mode.Should().BeNull("a page has no modes");
        ViewRequests.From(Request("GET", ("Sec-Purpose", "prefetch")), page, Reader, ViewSource.Viewer)!.Prefetch.Should().BeTrue();
        ViewRequests.From(Request("HEAD"), page, Reader, ViewSource.Viewer).Should().BeNull();

        ViewRequests.From(Request("HEAD"), guide, Reader, ViewSource.Viewer, GuideMode.Scroll).Should().BeNull();
        ViewRequests.From(Request("POST"), guide, Reader, ViewSource.Viewer, GuideMode.Scroll).Should().BeNull();
        ViewRequests.From(Request("GET", ("Sec-Purpose", "prefetch;prerender")), guide, Reader, ViewSource.Viewer, GuideMode.Scroll)!.Prefetch.Should().BeTrue();
        ViewRequests.From(Request("GET", ("Purpose", "prefetch")), guide, Reader, ViewSource.Viewer, GuideMode.Scroll)!.Prefetch.Should().BeTrue();
        ViewRequests.From(Request("GET", ("X-Purpose", "preview")), guide, Reader, ViewSource.Viewer, GuideMode.Scroll)!.Prefetch.Should().BeTrue();
        ViewRequests.From(Request("GET", ("X-Moz", "prefetch")), guide, Reader, ViewSource.Viewer, GuideMode.Scroll)!.Prefetch.Should().BeTrue();
    }

    [Fact]
    public async Task Prefetches_robots_and_the_owner_are_turned_away_before_anything_is_read()
    {
        // No database: a reading that is not counted never reaches it.
        var recorder = new ViewRecorder(null!, null!, null!, Microsoft.Extensions.Options.Options.Create(new AnalyticsOptions()), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<ViewRecorder>.Instance);
        var owner = Guid.CreateVersion7();
        var view = new ViewRequest(ItemRef.Guide(Guid.CreateVersion7()), Workspace, owner, Reader, ViewSource.Viewer, "203.0.113.7", "Firefox/140.0");

        (await recorder.RecordAsync(null, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await recorder.RecordAsync(view with { Prefetch = true }, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await recorder.RecordAsync(view with { UserAgent = "Googlebot/2.1" }, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await recorder.RecordAsync(view with { UserId = owner }, TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(7, 7)]
    [InlineData(30, 30)]
    [InlineData(90, 90)]
    [InlineData(null, 30)]
    [InlineData(0, 30)]
    [InlineData(31, 30)]
    [InlineData(-7, 30)]
    [InlineData(100000, 30)]
    public void A_report_covers_7_30_or_90_days(int? asked, int expected) =>
        AnalyticsReports.PeriodOf(asked).Should().Be(expected);

    [Fact]
    public void Every_day_of_a_period_is_in_the_report_oldest_first()
    {
        var from = new DateOnly(2027, 2, 26);
        var to = new DateOnly(2027, 3, 3);

        var days = AnalyticsReports.Fill(from, to, [new ViewDay(new DateOnly(2027, 3, 1), 5, 3), new ViewDay(new DateOnly(2027, 2, 27), 1, 1)]);

        days.Select(d => d.Day.ToString("MM-dd", CultureInfo.InvariantCulture)).Should().Equal("02-26", "02-27", "02-28", "03-01", "03-02", "03-03");
        days.Select(d => (d.Views, d.Visitors)).Should().Equal((0, 0), (1, 1), (0, 0), (5, 3), (0, 0), (0, 0));
    }

    [Fact]
    public void Days_are_named_in_the_readers_language_and_the_chart_is_described_in_words()
    {
        var l = new Nabu.Infrastructure.Localization.NeutralStringLocalizer();
        var days = AnalyticsReports.Fill(new DateOnly(2027, 3, 8), new DateOnly(2027, 3, 10), [new ViewDay(new DateOnly(2027, 3, 9), 12, 4)]);

        using (Nabu.Infrastructure.Localization.CultureScope.For("en-GB"))
        {
            Dates.DayMonth(new DateOnly(2027, 3, 9)).Should().Be("9 Mar");
            var chart = ViewsChart.For(days, l);
            chart.Summary.Should().Be("Views per day from 8 Mar to 10 Mar: 12 in all, the most on 9 Mar (12).");
            chart.Days.Select(d => (d.Day, d.Label, d.Views, d.Visitors)).Should().Equal(("2027-03-08", "8 Mar", 0, 0), ("2027-03-09", "9 Mar", 12, 4), ("2027-03-10", "10 Mar", 0, 0));
        }

        using (Nabu.Infrastructure.Localization.CultureScope.For("en-US"))
        {
            Dates.DayMonth(new DateOnly(2027, 3, 9)).Should().Be("Mar 9");
        }

        ViewsChart.For(AnalyticsReports.Fill(new DateOnly(2027, 3, 8), new DateOnly(2027, 3, 9), []), l).Summary.Should().EndWith(": none.");
    }

    private static DefaultHttpContext Request(string method, params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Headers.UserAgent = "Firefox";
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }
}
