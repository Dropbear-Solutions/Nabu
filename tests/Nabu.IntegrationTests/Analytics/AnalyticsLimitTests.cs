using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Analytics;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Analytics;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Analytics;

/// <summary>
/// ANL-06: the operator limits what any workspace may record (<c>Analytics:MaxMode</c>). Here the server allows anonymous
/// counts at most: a workspace that chose to name readers runs anonymously, cannot choose names again, and what was
/// recorded with names before the limit loses them at the next clean-up.
/// </summary>
public sealed class AnalyticsLimitTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Olive = "olive@limited.example";
    private const string Vic = "vic@limited.example";
    private const string UserAgent = AnalyticsFixture.UserAgent;

    private readonly NabuAppFactory _factory = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
    private TestBrowser _olive = null!;
    private TestBrowser _vic = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory.Settings["Analytics:MaxMode"] = "Anonymous";
        _olive = new TestBrowser(_factory);
        _olive.Client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        await _olive.SetupOwnerAsync(_factory, Olive, "Limited");
        _vic = await _olive.AddMemberAsync(_factory, Vic, WorkspaceRole.Viewer);
        _vic.Client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public async ValueTask DisposeAsync()
    {
        _olive.Dispose();
        _vic.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task A_workspace_cannot_name_readers_beyond_the_servers_limit()
    {
        var guide = await _factory.CreateGuideAsync(Olive, "Booking a desk");
        await _factory.ShareAsync(guide.Id, Vic, SharePermission.View);

        // The workspace chose named analytics before the operator set the limit.
        await GuideData.QueryAsync(_factory, db => db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.AnalyticsMode, AnalyticsMode.Named), Ct));
        var vic = await _factory.UserIdAsync(Vic);
        await GuideData.QueryAsync(_factory, async db =>
        {
            var workspaceId = await db.Guides.Where(g => g.Id == guide.Id).Select(g => g.WorkspaceId).SingleAsync(Ct);
            db.GuideViews.Add(new GuideView { GuideId = guide.Id, WorkspaceId = workspaceId, ViewedUtc = DateTime.UtcNow.AddDays(-1), VisitorHash = new byte[GuideView.VisitorHashLength], UserId = vic });
            return await db.SaveChangesAsync(Ct);
        });

        (await _vic.GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await GuideData.QueryAsync(_factory, db => db.OutboxMessages.Where(m => m.Type == ItemViewed.Name).Select(m => m.PayloadJson).SingleAsync(Ct)))
            .Should().NotContain(vic.ToString(), "ADR 0080: the name is left out before the reading reaches the outbox");
        await _factory.RunJobsAsync();
        var recorded = await GuideData.QueryAsync(_factory, db => db.GuideViews.Where(v => v.GuideId == guide.Id).OrderByDescending(v => v.ViewedUtc).FirstAsync(Ct));
        recorded.UserId.Should().BeNull("the server allows anonymous counts at most");

        var settings = await _olive.OpenAsync("/w/limited/settings");
        settings.QuerySelector("#analytics-named")!.HasAttribute("disabled").Should().BeTrue();
        settings.QuerySelector("#analytics-anonymous")!.HasAttribute("checked").Should().BeTrue("the workspace runs under the limit");
        settings.QuerySelector("#analytics-limit").Should().NotBeNull();

        await _olive.SubmitAsync("#analytics-form", new Dictionary<string, string?> { ["AnalyticsMode"] = nameof(AnalyticsMode.Named) });
        (await GuideData.QueryAsync(_factory, db => db.Workspaces.Select(w => w.AnalyticsMode).SingleAsync(Ct))).Should().Be(AnalyticsMode.Named, "the refused choice changed nothing");

        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<AnalyticsCleanupTask>().Single().RunAsync(Ct);
        }

        (await GuideData.QueryAsync(_factory, db => db.GuideViews.CountAsync(v => v.UserId != null, Ct))).Should().Be(0, "names recorded before the limit are taken off");
        (await GuideData.QueryAsync(_factory, db => db.GuideViews.CountAsync(v => v.GuideId == guide.Id, Ct))).Should().Be(2, "the readings themselves stay");
    }
}
