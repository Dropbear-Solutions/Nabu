using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Library;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// Marks every text the services and jobs localise with the UI culture it was produced in ("[de-DE] …"), so a test can
/// tell whose language a message was written in.
/// </summary>
internal sealed class LanguageMarkingLocalizer(IStringLocalizer inner) : IStringLocalizer
{
    public LocalizedString this[string name] => Mark(inner[name]);

    public LocalizedString this[string name, params object[] arguments] => Mark(inner[name, arguments]);

    public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => inner.GetAllStrings(includeParentCultures);

    private static LocalizedString Mark(LocalizedString text) =>
        new(text.Name, $"[{CultureInfo.CurrentUICulture.Name}] {text.Value}", text.ResourceNotFound, text.SearchedLocation);
}

/// <summary>An application that lets each person start two bulk actions per window, and marks the language of every text.</summary>
public sealed class BulkActionSettingsFixture(SqlServerFixture sql) : AppFixture(sql)
{
    public override ValueTask InitializeAsync()
    {
        Factory.Settings["RateLimiting:BulkActionPermitLimit"] = "2";
        Factory.ServiceOverrides.Add(services => services.Replace(ServiceDescriptor.Singleton<IStringLocalizer>(provider =>
            new LanguageMarkingLocalizer(provider.GetRequiredService<IStringLocalizerFactory>().Create(typeof(SharedResource))))));
        return base.InitializeAsync();
    }
}

/// <summary>LIB-09 (ADR 0032): the rate limit on starting bulk actions (SEC-11), and the language of what they report (L10N-01).</summary>
public sealed class BulkActionSettingsTests(BulkActionSettingsFixture app) : IClassFixture<BulkActionSettingsFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_person_may_start_only_a_few_bulk_actions_per_window()
    {
        await app.Factory.CreateOwnerOfNewWorkspaceAsync("olive@example.com", "Rate");
        var workspace = await app.Factory.WorkspaceIdAsync("Rate");
        await app.Factory.AddMemberAsync(workspace, "ed@example.com", WorkspaceRole.Editor);
        using var olive = await SignInAsync("olive@example.com");
        using var ed = await SignInAsync("ed@example.com");
        var guide = await app.Factory.CreateTextGuideAsync("olive@example.com", "Rate limited");

        for (var i = 0; i < 2; i++)
        {
            (await olive.RunBulkAsync(app.Factory, new { action = "tag", guideIds = new[] { guide }, tag = $"Tag {i}" })).Status.Should().Be("Completed");
        }

        var limited = await olive.StartBulkAsync(new { action = "tag", guideIds = new[] { guide }, tag = "Too many" });
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull("the rate limiter refused it, not the one-at-a-time rule");
        (await ed.StartBulkAsync(new { action = "tag", guideIds = new[] { guide }, tag = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Accepted, "each person has a limit of their own");
        await app.Factory.RunJobsAsync();
    }

    [Fact]
    public async Task Reasons_and_progress_are_written_in_the_requesters_language()
    {
        await app.Factory.CreateOwnerOfNewWorkspaceAsync("ada@example.com", "Languages");
        var workspace = await app.Factory.WorkspaceIdAsync("Languages");
        var deniseId = await app.Factory.AddMemberAsync(workspace, "denise@example.com", WorkspaceRole.Editor);
        await app.Factory.AddMemberAsync(workspace, "eli@example.com", WorkspaceRole.Editor);
        using var denise = await SignInAsync("denise@example.com");
        var readOnly = await app.Factory.CreateTextGuideAsync("eli@example.com", "Only to read");
        await app.Factory.ShareAsync(readOnly, "denise@example.com", SharePermission.View);

        // Denise reads Nabu in German; the job runs outside her requests, so it uses her profile.
        await GuideData.ExecuteAsync(app.Factory, db => db.Users.Where(u => u.Id == deniseId).ExecuteUpdateAsync(set => set.SetProperty(u => u.Culture, "de-DE"), Ct));
        var result = await denise.RunBulkAsync(app.Factory, new { action = "delete", guideIds = new[] { readOnly, Guid.CreateVersion7() } });

        result.SkippedGuides![0].Reason.Should().Be("[de-DE] Only the guide's owner or a workspace admin can delete it.", "the refusal is written when the guide is processed");
        result.SkippedGuides[1].Reason.Should().NotStartWith("[de-DE]").And.EndWith("The guide was not found.", "\"not found\" is written when the report is read");

        // A bulk action that dies is failed by the clean-up; the message pushed to her pages is in German too.
        await using var hub = BulkActions.Hub(app.Factory, denise);
        var updates = new ConcurrentQueue<BulkActionDto>();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<BulkActionDto>("bulkActionUpdated", update =>
        {
            updates.Enqueue(update);
            if (update.Status == "Failed")
            {
                failed.TrySetResult();
            }
        });
        await hub.StartAsync(Ct);
        var stuck = await denise.QueueBulkAsync(new { action = "delete", guideIds = new[] { readOnly } });
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            await db.BulkActions.Where(a => a.Id == stuck.Id).ExecuteUpdateAsync(set => set.SetProperty(a => a.UpdatedUtc, DateTime.UtcNow.AddHours(-2)), Ct);
            await db.Jobs.Where(j => j.Type == BulkActionJob.JobType && j.Status == JobStatus.Pending).ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, JobStatus.Failed), Ct);
        });
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IMaintenanceTask>().Single(t => t is BulkActionCleanupTask).RunAsync(Ct);
        }

        await failed.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        updates.Single(u => u.Id == stuck.Id).FailureReason.Should().Be("[de-DE] " + BulkActionService.GenericFailure);
    }

    private async Task<TestBrowser> SignInAsync(string email)
    {
        var browser = new TestBrowser(app.Factory);
        (await browser.SignInAsync(email)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        return browser;
    }
}
