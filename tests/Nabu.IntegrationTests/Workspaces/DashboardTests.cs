using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Pages;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// ADM-01 (ADR 0044): the workspace's dashboard counts its members by role, its guides by status and the space its
/// screenshots take (each stored file once), and shows the latest audit entries; only Owners and Admins open it.
/// ADM-01 (ADR 0075): it counts pages and the files uploaded to them, the space everything takes, and charts the
/// recordings of the last 30 days.
/// </summary>
public sealed class DashboardTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    [Fact]
    public async Task Owners_and_admins_see_the_workspace_at_a_glance()
    {
        var first = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Dashboard guide", uniqueImage: true);
        await app.Factory.CreateGuideAsync(GuideFixture.Eve, "Dashboard copy");
        (await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{first.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();

        var page = await app.Browser(GuideFixture.Ada).OpenAsync("/w/acme/dashboard");
        Figure(page, "members").Should().Be("6", "Olive, Ada, Ed, Eve, Nia and Vic");
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var live = await GuideData.QueryAsync(app.Factory, db => db.Guides.CountAsync(g => g.WorkspaceId == acme && g.DeletedUtc == null, TestContext.Current.CancellationToken));
        Figure(page, "guides").Should().Be(live.ToString(System.Globalization.CultureInfo.InvariantCulture), "a guide in the trash is counted there, not among the guides");
        Breakdown(page, "members").Should().Equal(("Owners and admins", "2"), ("Editors", "3"), ("Viewers", "1"), ("Guests", "0"));
        page.QuerySelector("#dashboard-figures")!.TextContent.Should().Contain("In the trash: 1");
        Figure(page, "storage").Should().MatchRegex(@"^\d+(\.\d)? KB$", "two different screenshots of a few kilobytes, each counted once");
        page.QuerySelectorAll("#top-owners tbody tr").Select(r => r.TextContent).Should().Contain(t => t.Contains("eve"));
        page.QuerySelectorAll("#recent-activity li").Should().Contain(li => li.GetAttribute("data-action") == "guide.deleted");

        TestBrowser.Location(await app.Browser(GuideFixture.Ed).GetAsync("/w/acme/dashboard")).Should().StartWith("/Account/AccessDenied");
    }

    [Fact]
    public async Task Invitations_waiting_and_deactivated_members_are_counted()
    {
        // ADM-01: users active, invited and deactivated. Active members are the figure above; these two are under it.
        var ada = app.Browser(GuideFixture.Ada);
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var (invited, deactivated) = Footer(await ada.OpenAsync("/w/acme/dashboard"));

        (await ada.SendJsonAsync(HttpMethod.Post, "/api/v1/workspace/invitations", new { email = "dashboard-invite@example.com", role = "Viewer" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var leaver = await app.Factory.AddMemberAsync(acme, "dashboard-leaver@example.com", WorkspaceRole.Viewer);
        var adaId = await app.Factory.UserIdAsync(GuideFixture.Ada);
        (await ada.SendJsonAsync(HttpMethod.Post, $"/api/v1/workspace/members/{leaver}/deactivate", new { receiverId = adaId }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var page = await ada.OpenAsync("/w/acme/dashboard");
        Footer(page).Should().Be((invited + 1, deactivated + 1));
        page.QuerySelector("#member-footer")!.TextContent.Trim().Should().Be($"Invitations waiting: {invited + 1}. Deactivated: {deactivated + 1}.");
        Figure(page, "members").Should().Be("6", "a deactivated member is not counted among the members");
    }

    [Fact]
    public async Task Pages_their_files_and_the_recordings_of_each_day_are_counted()
    {
        var ed = app.Browser(GuideFixture.Ed);
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var edId = await app.Factory.UserIdAsync(GuideFixture.Ed);
        var handbook = (await ed.CreatePageAsync("Dashboard handbook")).GetProperty("id").GetGuid();
        var content = new byte[50_000];
        Random.Shared.NextBytes(content);
        await ed.UploadedAsync(handbook, await ed.AddBlockAsync(handbook, "File", new { text = "Forms" }), content, "forms.bin", "application/octet-stream");
        var old = (await ed.CreatePageAsync("Old handbook")).GetProperty("id").GetGuid();
        (await ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{old}")).StatusCode.Should().Be(HttpStatusCode.OK, "the page goes to the trash");

        // Two recordings today, one three days ago, and one too long ago to be charted.
        var today = DateTime.UtcNow.Date;
        await GuideData.ExecuteAsync(app.Factory, db =>
        {
            foreach (var started in new[] { DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(-2), today.AddDays(-3).AddHours(9), today.AddDays(-40) })
            {
                db.Recordings.Add(new Recording { WorkspaceId = acme, UserId = edId, Status = RecordingStatus.Complete, StartedUtc = started });
            }

            return Task.CompletedTask;
        });

        var dashboard = await app.Browser(GuideFixture.Ada).OpenAsync("/w/acme/dashboard");
        Figure(dashboard, "pages").Should().Be("1");
        Breakdown(dashboard, "pages").Should().Equal(("Images, videos and files", "1"));
        dashboard.QuerySelector("[aria-labelledby='figure-pages']")!.TextContent.Should().Contain("In the trash: 1");
        Breakdown(dashboard, "storage").Should().Contain(("Page media (1)", "48.8 KB"));

        var canvas = dashboard.QuerySelector("#recordings-chart")!;
        var days = JsonDocument.Parse(canvas.GetAttribute("data-days")!).RootElement.EnumerateArray().ToList();
        days.Should().HaveCount(30);
        days[^1].GetProperty("day").GetString().Should().Be(today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        days[^1].GetProperty("count").GetInt32().Should().Be(2);
        days[^4].GetProperty("count").GetInt32().Should().Be(1);
        days.Sum(d => d.GetProperty("count").GetInt32()).Should().Be(3, "the one 40 days ago is outside the chart");
        canvas.GetAttribute("aria-label").Should().Contain("3 in all");
        dashboard.QuerySelectorAll("#recordings-table tbody tr").Should().HaveCount(30);
        dashboard.QuerySelectorAll("script").Select(s => s.GetAttribute("src") ?? string.Empty).Should().Contain(src => src.StartsWith("/lib/chart.js/", StringComparison.Ordinal));
    }

    private static List<(string Label, string Value)> Breakdown(AngleSharp.Html.Dom.IHtmlDocument page, string name) =>
        [.. page.QuerySelectorAll($"[data-breakdown='{name}'] dt").Select(dt => (dt.TextContent.Trim(), dt.NextElementSibling!.TextContent.Trim()))];

    private static (int Invitations, int Deactivated) Footer(AngleSharp.Html.Dom.IHtmlDocument page)
    {
        var footer = page.QuerySelector("#member-footer")!;
        return (int.Parse(footer.GetAttribute("data-invitations")!, System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(footer.GetAttribute("data-deactivated")!, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string Figure(AngleSharp.Html.Dom.IHtmlDocument page, string name) =>
        page.QuerySelector($"[data-figure='{name}']")!.TextContent.Trim();
}
