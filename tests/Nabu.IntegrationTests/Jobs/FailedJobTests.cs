using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;
using Nabu.Infrastructure.Recordings;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.Web.Configuration;
using static Nabu.IntegrationTests.Recordings.Recorder;

namespace Nabu.IntegrationTests.Jobs;

/// <summary>
/// NFR-08: background work that failed for good is not left behind. The operator lists it and puts it back in the
/// queue (<c>jobs list</c>, <c>jobs retry</c>); the Owners and Admins of a workspace see its own failed work on the
/// dashboard and try it again there, and nobody else can. A guide generation that failed for good can be tried again.
/// </summary>
public sealed class FailedJobTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_operator_lists_a_generation_that_failed_for_good_and_tries_it_again()
    {
        // A screenshot goes missing from storage, so every attempt to make the guide fails.
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var recordingId = await StartAsync(ed);
        await UploadAllAsync(ed, recordingId, Click(1, "Save", "#save"));
        var key = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.Where(e => e.RecordingId == recordingId).Select(e => e.ImageBlobKey!).SingleAsync(Ct));
        var blobs = app.Factory.Services.GetRequiredService<IBlobStore>();
        byte[] screenshot;
        await using (var stored = (await blobs.OpenReadAsync(key, Ct))!)
        {
            using var copy = new MemoryStream();
            await stored.CopyToAsync(copy, Ct);
            screenshot = copy.ToArray();
        }

        await blobs.DeleteAsync(key, Ct);
        (await CompleteAsync(ed, recordingId, 1)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var job = (await app.Factory.JobsAsync(GenerateGuideJob.JobType)).Single(j => j.PayloadJson.Contains(recordingId.ToString(), StringComparison.Ordinal));
        await FailForGoodAsync(job.Id);

        var recording = await GetAsync(ed, recordingId);
        recording.Status.Should().Be("Failed");
        (await EventCountAsync(app.Factory, recordingId)).Should().Be(1, "the screenshots of a generation that failed for good are kept, to try again");

        using var output = new StringWriter();
        (await JobCommands.ListAsync(app.Factory.Services, [], output)).Should().Be(JobCommands.Done);
        var listed = output.ToString();
        listed.Should().Contain($"{job.Id}  recording.generate  3 attempts  failed ").And.Contain(" UTC in workspace acme");
        listed.Should().Contain("    InvalidOperationException: A screenshot of the recording is missing from the blob store.");

        output.GetStringBuilder().Clear();
        (await JobCommands.ListAsync(app.Factory.Services, ["--all"], output)).Should().Be(JobCommands.Done);
        output.ToString().Should().MatchRegex(@"Type\s+Pending\s+Running\s+Failed").And.MatchRegex(@"recording\.generate\s+0\s+0\s+[1-9]");

        (await JobCommands.ListAsync(app.Factory.Services, ["--failed"], output)).Should().Be(JobCommands.Usage);
        (await JobCommands.RetryAsync(app.Factory.Services, [], output)).Should().Be(JobCommands.Usage);
        (await JobCommands.RetryAsync(app.Factory.Services, ["--failed"], output)).Should().Be(JobCommands.Usage, "trying every failed job again needs --yes");
        (await JobCommands.RetryAsync(app.Factory.Services, [job.Id.ToString(), "--failed", "--yes"], output)).Should().Be(JobCommands.Usage);
        (await JobCommands.RetryAsync(app.Factory.Services, ["not-an-id"], output)).Should().Be(JobCommands.Usage);
        (await JobCommands.RetryAsync(app.Factory.Services, [Guid.NewGuid().ToString()], output)).Should().Be(JobCommands.NotFound);

        // What stopped it is fixed; the operator tries it again and the worker makes the guide.
        await blobs.PutAsync(key, new MemoryStream(screenshot), Ct);
        output.GetStringBuilder().Clear();
        (await JobCommands.RetryAsync(app.Factory.Services, [job.Id.ToString()], output)).Should().Be(JobCommands.Done);
        output.ToString().Should().Contain($"Job {job.Id} is back in the queue");
        var back = await JobAsync(job.Id);
        back.Status.Should().Be(JobStatus.Pending);
        back.Attempts.Should().Be(0);
        (await GetAsync(ed, recordingId)).Status.Should().Be("Generating");
        (await JobCommands.RetryAsync(app.Factory.Services, [job.Id.ToString()], output)).Should().Be(JobCommands.NotFound, "it is no longer failed");

        await app.Factory.RunJobsAsync();
        (await JobAsync(job.Id)).Status.Should().Be(JobStatus.Succeeded);
        recording = await GetAsync(ed, recordingId);
        recording.Status.Should().Be("Complete");
        recording.GuideId.Should().Be(recordingId);

        // Audited, with no actor: the operator did it.
        var retried = await RetriedEventAsync(job.Id);
        retried.ActorUserId.Should().BeNull();
        retried.WorkspaceId.Should().Be(await app.Factory.WorkspaceIdAsync(GuideFixture.Acme));
        JsonDocument.Parse(retried.PayloadJson).RootElement.GetProperty("jobType").GetString().Should().Be("recording.generate");
    }

    [Fact]
    public async Task Every_failed_job_is_tried_again_except_one_whose_work_is_gone()
    {
        // A generation whose screenshots were removed a week after it failed cannot be tried again.
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var recordingId = await StartAsync(ed);
        await UploadAllAsync(ed, recordingId, Click(1, "Save", "#save"));
        (await CompleteAsync(ed, recordingId, 1)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var generation = (await app.Factory.JobsAsync(GenerateGuideJob.JobType)).Single(j => j.PayloadJson.Contains(recordingId.ToString(), StringComparison.Ordinal));
        await MarkFailedAsync(generation.Id);
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            await db.Recordings.Where(r => r.Id == recordingId)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, RecordingStatus.Failed).SetProperty(r => r.FailureReason, GenerateGuideJobHandler.GenericFailure), Ct);
            await db.RecordingEvents.Where(e => e.RecordingId == recordingId).ExecuteDeleteAsync(Ct);
        });

        // Work of the server's own, which belongs to no workspace.
        var own = await EnqueueAsync(new RenderStepImagesJob(app.Guide.Id), workspaceId: null);
        await MarkFailedAsync(own);

        using var output = new StringWriter();
        (await JobCommands.RetryAsync(app.Factory.Services, ["--failed", "--yes"], output)).Should().Be(JobCommands.Incomplete);
        output.ToString().Should().Contain($"Job {generation.Id} (recording.generate) cannot be tried again: The screenshots of this recording are no longer kept");
        output.ToString().Should().MatchRegex(@"\d+ failed jobs? (is|are) back in the queue");
        (await JobAsync(generation.Id)).Status.Should().Be(JobStatus.Failed);
        (await JobAsync(own)).Status.Should().Be(JobStatus.Pending);

        await app.Factory.RunJobsAsync();
        (await JobAsync(own)).Status.Should().Be(JobStatus.Succeeded);
        (await RetriedEventAsync(own)).WorkspaceId.Should().BeNull();
        (await app.Factory.EventsAsync("job.retried")).Should().NotContain(p => p.Contains(generation.Id.ToString(), StringComparison.Ordinal), "nothing was tried again");
    }

    [Fact]
    public async Task Owners_and_admins_see_their_workspace_failures_on_the_dashboard_and_try_them_again()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var globex = await app.Factory.WorkspaceIdAsync(GuideFixture.Globex);
        var mallory = app.Browser(GuideFixture.Mallory);
        await mallory.OpenAsync("/");
        var globexSlug = await GuideData.QueryAsync(app.Factory, db => db.Workspaces.Where(w => w.Id == globex).Select(w => w.Slug!).SingleAsync(Ct));
        var globexGuide = await app.Factory.CreateGuideAsync(GuideFixture.Mallory, "Globex onboarding");
        var ours = await EnqueueAsync(new RenderStepImagesJob(app.Guide.Id), acme);
        var theirs = await EnqueueAsync(new RenderStepImagesJob(globexGuide.Id), globex);
        var nobodys = await EnqueueAsync(new RenderStepImagesJob(app.Guide.Id), workspaceId: null);
        foreach (var id in new[] { ours, theirs, nobodys })
        {
            await MarkFailedAsync(id);
        }

        // Each workspace sees its own failures, with what they were for, and nothing of another's.
        var ada = app.Browser(GuideFixture.Ada);
        var page = await ada.OpenAsync("/w/acme/dashboard");
        var item = page.QuerySelector($"#failed-work li[data-job-id='{ours}']");
        item.Should().NotBeNull();
        item!.TextContent.Should().Contain("Preparing the screenshots of a guide").And.Contain("Attempts: 3");
        item.QuerySelector("a[data-subject='guide']")!.TextContent.Should().Be("How to file an expense");
        page.QuerySelector($"#failed-work li[data-job-id='{theirs}']").Should().BeNull();
        page.QuerySelector($"#failed-work li[data-job-id='{nobodys}']").Should().BeNull("work of no workspace is the operator's");

        var theirPage = await mallory.OpenAsync($"/w/{globexSlug}/dashboard");
        theirPage.QuerySelector($"#failed-work li[data-job-id='{theirs}']").Should().NotBeNull();
        theirPage.QuerySelector($"#failed-work li[data-job-id='{ours}']").Should().BeNull();

        // Another workspace's Owner cannot try it again, from their dashboard or from this one.
        (await mallory.PostAsync($"/w/{globexSlug}/dashboard?handler=RetryJob&id={ours}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.Redirect);
        await mallory.PostAsync($"/w/acme/dashboard?handler=RetryJob&id={ours}", new Dictionary<string, string?>());
        (await JobAsync(ours)).Status.Should().Be(JobStatus.Failed);

        // Nor can an Editor or a Viewer of the workspace.
        foreach (var person in new[] { GuideFixture.Ed, GuideFixture.Vic })
        {
            var browser = app.Browser(person);
            await browser.OpenAsync("/");
            var refused = await browser.PostAsync($"/w/acme/dashboard?handler=RetryJob&id={ours}", new Dictionary<string, string?>());
            TestBrowser.Location(refused).Should().StartWith("/Account/AccessDenied");
            (await JobAsync(ours)).Status.Should().Be(JobStatus.Failed, $"{person} does not manage the workspace");
        }

        // An Admin tries it again; it runs, and leaves the list.
        await ada.OpenAsync("/w/acme/dashboard");
        page = await ada.SubmitAndFollowAsync($"#failed-work li[data-job-id='{ours}'] form");
        page.QuerySelector(".alert-success[role='status']")!.TextContent.Should().Contain("The work is being tried again.");
        page.QuerySelector($"#failed-work li[data-job-id='{ours}']").Should().BeNull();
        var back = await JobAsync(ours);
        back.Status.Should().Be(JobStatus.Pending);
        back.Attempts.Should().Be(0);
        var retried = await RetriedEventAsync(ours);
        retried.ActorUserId.Should().Be(await app.Factory.UserIdAsync(GuideFixture.Ada));
        retried.WorkspaceId.Should().Be(acme);

        await app.Factory.RunJobsAsync();
        (await JobAsync(ours)).Status.Should().Be(JobStatus.Succeeded);
        (await JobAsync(theirs)).Status.Should().Be(JobStatus.Failed);
        (await JobAsync(nobodys)).Status.Should().Be(JobStatus.Failed);
        (await ada.OpenAsync("/w/acme/audit")).QuerySelectorAll("[data-action='job.retried']").Should().NotBeEmpty();
    }

    /// <summary>Runs the job again each time its back-off is over, until it has failed for good.</summary>
    private async Task FailForGoodAsync(Guid jobId)
    {
        for (var attempt = 0; attempt < 12 && (await JobAsync(jobId)).Status != JobStatus.Failed; attempt++)
        {
            await GuideData.ExecuteAsync(app.Factory, async db => await db.Jobs
                .Where(j => j.Id == jobId && j.Status == JobStatus.Pending)
                .ExecuteUpdateAsync(set => set.SetProperty(j => j.RunAfterUtc, DateTime.UtcNow.AddMinutes(-1)), Ct));
            await app.Factory.RunJobsAsync();
        }

        (await JobAsync(jobId)).Status.Should().Be(JobStatus.Failed);
    }

    /// <summary>As the worker leaves a job after its last attempt failed.</summary>
    private Task MarkFailedAsync(Guid jobId) =>
        GuideData.ExecuteAsync(app.Factory, async db => await db.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(
            set => set
                .SetProperty(j => j.Status, JobStatus.Failed)
                .SetProperty(j => j.Attempts, 3)
                .SetProperty(j => j.LastError, "IOException: The disk is full.")
                .SetProperty(j => j.CompletedUtc, DateTime.UtcNow),
            Ct));

    private async Task<Guid> EnqueueAsync<TPayload>(TPayload payload, Guid? workspaceId)
        where TPayload : IJobPayload
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var job = scope.ServiceProvider.GetRequiredService<IJobQueue>().Enqueue(payload, DateTime.UtcNow.AddDays(1), workspaceId);
        await scope.ServiceProvider.GetRequiredService<NabuDbContext>().SaveChangesAsync(Ct);
        return job.Id;
    }

    private Task<Job> JobAsync(Guid id) =>
        GuideData.QueryAsync(app.Factory, db => db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id, Ct));

    private Task<OutboxMessage> RetriedEventAsync(Guid jobId) =>
        GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AsNoTracking()
            .SingleAsync(m => m.Type == "job.retried" && m.PayloadJson.Contains(jobId.ToString()), Ct));
}
