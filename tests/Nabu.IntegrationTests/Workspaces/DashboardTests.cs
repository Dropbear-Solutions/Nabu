using System.Net;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// ADM-01 (ADR 0044): the workspace's dashboard counts its members by role, its guides by status and the space its
/// screenshots take (each stored file once), and shows the latest audit entries; only Owners and Admins open it.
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
        Breakdown(page, "members").Should().Equal(("Owners and admins", "2"), ("Editors", "3"), ("Viewers", "1"), ("Guests", "0"));
        page.QuerySelector("#dashboard-figures")!.TextContent.Should().Contain("In the trash: 1");
        Figure(page, "storage").Should().MatchRegex(@"^\d+(\.\d)? KB$", "two different screenshots of a few kilobytes, each counted once");
        page.QuerySelectorAll("#top-owners tbody tr").Select(r => r.TextContent).Should().Contain(t => t.Contains("eve"));
        page.QuerySelectorAll("#recent-activity li").Should().Contain(li => li.GetAttribute("data-action") == "guide.deleted");

        TestBrowser.Location(await app.Browser(GuideFixture.Ed).GetAsync("/w/acme/dashboard")).Should().StartWith("/Account/AccessDenied");
    }

    private static List<(string Label, string Value)> Breakdown(AngleSharp.Html.Dom.IHtmlDocument page, string name) =>
        [.. page.QuerySelectorAll($"[data-breakdown='{name}'] dt").Select(dt => (dt.TextContent.Trim(), dt.NextElementSibling!.TextContent.Trim()))];

    private static string Figure(AngleSharp.Html.Dom.IHtmlDocument page, string name) =>
        page.QuerySelector($"[data-figure='{name}']")!.TextContent.Trim();
}
