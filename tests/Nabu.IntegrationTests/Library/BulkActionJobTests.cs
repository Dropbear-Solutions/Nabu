using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Library;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Jobs;
using Nabu.Infrastructure.Library;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using static Nabu.IntegrationTests.Library.BulkActionFixture;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// LIB-09 (ADR 0032): the bulk action job works a batch at a time and resumes from its cursor after a stop, without doing
/// a guide twice; a bulk export packs every guide's export into one zip that only its requester downloads, while they can
/// still read every guide in it, for a day.
/// </summary>
public sealed class BulkActionJobTests(BulkActionFixture app) : IClassFixture<BulkActionFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser EdBrowser => app.Browser(Ed);

    [Fact]
    public async Task A_long_bulk_action_hands_over_from_batch_to_batch_and_a_repeated_run_does_nothing()
    {
        var guides = new List<Guid>();
        for (var i = 0; i < BulkActionJobHandler.BatchSize + 5; i++)
        {
            guides.Add(await app.Factory.CreateTextGuideAsync(Ed, $"Batch {i:00}"));
        }

        await app.Factory.RunJobsAsync();
        var queued = await EdBrowser.QueueBulkAsync(new { action = "move", guideIds = guides, folderId = app.Finance.Id });

        (await ProcessOneAsync()).Should().BeTrue();

        var row = await app.Factory.BulkRowAsync(queued.Id);
        (row.Status, row.Position, row.BatchStart, row.Done).Should().Be((BulkActionStatus.Running, BulkActionJobHandler.BatchSize, BulkActionJobHandler.BatchSize, BulkActionJobHandler.BatchSize));
        var pending = (await app.Factory.JobsAsync(BulkActionJob.JobType)).Where(j => j.Status == JobStatus.Pending).ToList();
        pending.Should().ContainSingle().Which.PayloadJson.Should().Contain($"\"from\":{BulkActionJobHandler.BatchSize}");

        // The first run, delivered again (as after a crash once it had queued the next): it must not work beside it.
        await EnqueueAsync(new BulkActionJob(queued.Id, From: 0));
        await app.Factory.RunJobsAsync();

        var result = await EdBrowser.BulkStatusAsync(queued.Id);
        (result.Status, result.Processed, result.Done, result.Skipped).Should().Be(("Completed", guides.Count, guides.Count, 0));
        app.Notifications.For(queued.Id).Where(s => s.Status == BulkActionStatus.Running && s.Position > 0).Select(s => s.Position)
            .Should().Equal(Enumerable.Range(1, guides.Count), "every guide is done once, in order");
        (await app.Factory.EventsAsync("guide.moved")).Count(e => guides.Contains(JsonDocument.Parse(e).RootElement.GetProperty("guideId").GetGuid()))
            .Should().Be(guides.Count);
    }

    [Fact]
    public async Task A_bulk_action_stopped_part_way_resumes_from_its_cursor_without_doing_a_guide_twice()
    {
        var guides = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            guides.Add(await app.Factory.CreateTextGuideAsync(Ed, $"Resumed {i}"));
        }

        await app.Factory.RunJobsAsync();
        var queued = await EdBrowser.QueueBulkAsync(new { action = "export", guideIds = guides, format = "Markdown" });
        using var stop = new CancellationTokenSource();
        app.Notifications.OnSent = action =>
        {
            if (action.Id == queued.Id && action.Position == 3)
            {
                // The server shuts down after the third guide: the job's token is cancelled.
                stop.Cancel();
            }

            return Task.CompletedTask;
        };
        try
        {
            var run = () => app.Factory.Services.GetRequiredService<JobProcessor>().ProcessNextAsync("test", stop.Token);
            await run.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            app.Notifications.OnSent = null;
        }

        var stopped = await app.Factory.BulkRowAsync(queued.Id);
        (stopped.Status, stopped.Position, stopped.Done).Should().Be((BulkActionStatus.Running, 3, 3));

        // Another worker reclaims the job once the stopped worker's lease has run out.
        await GuideData.ExecuteAsync(app.Factory, db => db.Jobs.Where(j => j.Type == BulkActionJob.JobType && j.Status == JobStatus.Running)
            .ExecuteUpdateAsync(set => set.SetProperty(j => j.LockedUntilUtc, DateTime.UtcNow.AddMinutes(-1)), Ct));
        await app.Factory.RunJobsAsync();

        var result = await EdBrowser.BulkStatusAsync(queued.Id);
        (result.Status, result.Done, result.Skipped).Should().Be(("Completed", 6, 0));
        var exported = (await app.Factory.EventsAsync("export.requested"))
            .Select(e => JsonDocument.Parse(e).RootElement)
            .Where(e => e.GetProperty("exportId").GetGuid() == queued.Id)
            .Select(e => e.GetProperty("guideId").GetGuid());
        exported.Should().BeEquivalentTo(guides, "each guide is exported, and audited, once");
        var zip = await DownloadAsync(EdBrowser, result);
        Exports.ZipEntries(zip).Select(e => e.Key).Where(k => k.EndsWith("/guide.md", StringComparison.Ordinal))
            .Should().BeEquivalentTo(Enumerable.Range(0, 6).Select(i => $"Resumed {i}/guide.md"));
    }

    [Fact]
    public async Task A_guide_the_requester_deleted_while_the_action_ran_counts_as_done()
    {
        var first = await app.Factory.CreateTextGuideAsync(Ed, "Deleted meanwhile");
        var second = await app.Factory.CreateTextGuideAsync(Ed, "Deleted by the action");
        var queued = await EdBrowser.QueueBulkAsync(new { action = "delete", guideIds = new[] { first, second } });

        // As if the job had deleted it and stopped before saving so: when the job starts, the guide is in Ed's trash.
        app.Notifications.OnSent = async action =>
        {
            if (action.Id == queued.Id && action.Position == 0)
            {
                await app.Factory.TrashGuideAsync(first, app.EdId);
            }
        };
        try
        {
            await app.Factory.RunJobsAsync();
        }
        finally
        {
            app.Notifications.OnSent = null;
        }

        var result = await EdBrowser.BulkStatusAsync(queued.Id);
        (result.Done, result.Skipped).Should().Be((2, 0));
    }

    [Fact]
    public async Task A_markdown_bulk_export_puts_each_guide_in_a_folder_of_its_own_with_flattened_images()
    {
        var mine = await app.Factory.CreateGuideAsync(Ed, "Expenses");
        var twin = await app.Factory.CreateGuideAsync(Ed, "expenses");
        var shared = await app.Factory.CreateGuideAsync(Eve, "Travel");
        await app.Factory.ShareAsync(shared.Id, Ed, SharePermission.View);
        var hidden = await app.Factory.CreateGuideAsync(Olive, "Board pay", app.Board.Id);

        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "export", guideIds = new[] { mine.Id, hidden.Id, twin.Id, shared.Id }, format = "Markdown" });

        (result.Status, result.Format, result.Done, result.Skipped).Should().Be(("Completed", "Markdown", 3, 1));
        result.SkippedGuides.Should().Equal(new SkippedGuideDto(hidden.Id, null, "The guide was not found."));
        result.FileName.Should().Be($"Guides {result.CompletedUtc:yyyy-MM-dd} (Markdown).zip");
        result.DownloadUrl.Should().Be($"{BulkActions.StatusPath(result.Id)}/file");
        result.ExpiresUtc.Should().BeCloseTo(DateTime.UtcNow.AddDays(1), TimeSpan.FromMinutes(5));

        var download = await EdBrowser.GetAsync(result.DownloadUrl!);
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        download.Content.Headers.ContentDisposition!.FileNameStar.Should().Be(result.FileName);
        download.Headers.CacheControl!.NoStore.Should().BeTrue();
        var entries = Exports.ZipEntries(await download.Content.ReadAsByteArrayAsync(Ct));
        entries.Select(e => e.Key).Should().Equal(
            "Expenses/guide.md", "Expenses/images/step-001.png",
            "expenses (2)/guide.md", "expenses (2)/images/step-001.png",
            "Travel/guide.md", "Travel/images/step-001.png");
        Encoding.UTF8.GetString(entries[0].Value).Should().StartWith("# Expenses\n").And.Contain("![Screenshot of step 1: Click New expense](images/step-001.png)");
        foreach (var image in entries.Where(e => e.Key.EndsWith(".png", StringComparison.Ordinal)))
        {
            GuideData.SecretDetail(image.Value).Should().BeLessThan(10, "the blurred region is destroyed in every export (PRV-02)");
        }

        Exports.ReadableText(await download.Content.ReadAsByteArrayAsync(Ct)).Should().NotContain("Board pay");
        var key = (await app.Factory.BulkRowAsync(result.Id)).BlobKey;
        key.Should().Be($"exports/bulk/{result.Id:N}.zip");
        (await EdBrowser.GetAsync($"/media/{key}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "exports are never served as media");
        (await GuideData.QueryAsync(app.Factory, db => db.BulkActionItems.CountAsync(i => i.BulkActionId == result.Id && i.PartBlobKey != null, Ct)))
            .Should().Be(0, "each guide's own export is deleted once it is in the zip");
    }

    [Fact]
    public async Task Guide_files_and_pdfs_go_into_the_zip_as_they_are()
    {
        var first = await app.Factory.CreateGuideAsync(Ed, "Onboarding");
        var second = await app.Factory.CreateTextGuideAsync(Ed, "Offboarding", steps: ["Hand in the laptop."]);

        var native = await EdBrowser.RunBulkAsync(app.Factory, new { action = "export", guideIds = new[] { first.Id, second }, format = "Native" });
        var nativeEntries = Exports.ZipEntries(await DownloadAsync(EdBrowser, native));
        nativeEntries.Select(e => e.Key).Should().Equal("Onboarding.nabu.zip", "Offboarding.nabu.zip");
        Exports.ZipEntries(nativeEntries[1].Value).Select(e => e.Key).Should().Equal("guide.json");
        native.FileName.Should().EndWith("(Nabu guide files).zip");

        var pdf = await EdBrowser.RunBulkAsync(app.Factory, new { action = "export", guideIds = new[] { second }, format = "Pdf" });
        var pdfEntries = Exports.ZipEntries(await DownloadAsync(EdBrowser, pdf));
        pdfEntries.Select(e => e.Key).Should().Equal("Offboarding.pdf");
        Exports.PdfText(pdfEntries[0].Value).Should().Contain("Offboarding").And.Contain("Hand in the laptop.");
    }

    [Fact]
    public async Task Only_the_requester_downloads_the_zip_and_only_while_they_can_read_every_guide_in_it()
    {
        var shared = await app.Factory.CreateGuideAsync(Eve, "Shared for a while");
        await app.Factory.ShareAsync(shared.Id, Ed, SharePermission.View);
        var mine = await app.Factory.CreateGuideAsync(Ed, "Always mine");
        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "export", guideIds = new[] { mine.Id, shared.Id }, format = "Native" });
        var file = $"{BulkActions.StatusPath(result.Id)}/file";

        // Eve can read both guides and export them herself, but this zip is not hers; nor is it Olive's, the owner's.
        foreach (var person in new[] { Eve, Olive, Vic, Mallory })
        {
            (await app.Browser(person).GetAsync(file)).StatusCode.Should().Be(HttpStatusCode.NotFound, person);
            (await app.Browser(person).GetAsync(BulkActions.StatusPath(result.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound, person);
        }

        using var bearer = await app.BearerAsync(Ed);
        (await bearer.GetAsync(new Uri(file, UriKind.Relative), Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "API clients download it too");

        // SEC-15, as for a single export: once Ed cannot read one of its guides, the zip is not served to him either.
        await app.Factory.UnshareAsync(shared.Id, Ed);
        (await EdBrowser.GetAsync(file)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var status = await EdBrowser.BulkStatusAsync(result.Id);
        (status.DownloadUrl, status.FileName).Should().Be(((string?)null, (string?)null));
    }

    [Fact]
    public async Task A_zip_with_a_page_is_served_only_while_Ed_can_read_the_page_and_every_guide_shown_on_it_WP_1_1()
    {
        // Eve's page, in her personal space, shows a guide of hers shared with Ed and one Ed never reads.
        var shown = await app.Factory.CreateGuideAsync(Eve, "Shown to Ed on the page");
        await app.Factory.ShareAsync(shown.Id, Ed, SharePermission.View);
        var never = await app.Factory.CreateGuideAsync(Eve, "Never Ed's");
        var page = await Pages.PageData.CreatePageAsync(app.Factory, app.Acme, app.EveId, "Binder for Ed");
        await GuideData.ExecuteAsync(app.Factory, db =>
        {
            db.PageBlocks.AddRange(new[] { shown.Id, never.Id }.Select((id, i) => new Core.Pages.PageBlock
            {
                PageId = page,
                SortOrder = 1000 + i,
                Kind = Core.Pages.PageBlockKind.Guide,
                GuideId = id,
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
            }));
            return Task.CompletedTask;
        });
        await app.Factory.GrantAsync(app.Acme, Core.Permissions.ItemRef.Page(page), app.EdId, Core.Permissions.AccessLevel.View, app.EveId);
        var mine = await app.Factory.CreateGuideAsync(Ed, "Ed's own, beside the page");

        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "export", guideIds = new[] { mine.Id }, pageIds = new[] { page }, format = "Html" });
        result.Done.Should().Be(2);
        var file = $"{BulkActions.StatusPath(result.Id)}/file";
        var html = Encoding.UTF8.GetString(Exports.ZipEntries(await DownloadAsync(EdBrowser, result)).Single(e => e.Key.StartsWith("Binder for Ed", StringComparison.Ordinal)).Value);
        html.Should().Contain("Shown to Ed on the page").And.NotContain("Never Ed's");

        // Losing the guide shown on the page takes the zip away, as losing the page does; the guide Ed never read does not.
        await app.Factory.UnshareAsync(shown.Id, Ed);
        (await EdBrowser.GetAsync(file)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await EdBrowser.BulkStatusAsync(result.Id)).DownloadUrl.Should().BeNull();
        await app.Factory.ShareAsync(shown.Id, Ed, SharePermission.View);
        (await EdBrowser.GetAsync(file)).StatusCode.Should().Be(HttpStatusCode.OK);

        await GuideData.ExecuteAsync(app.Factory, db => db.Grants.Where(g => g.ItemId == page && g.PrincipalId == app.EdId).ExecuteDeleteAsync(Ct));
        (await EdBrowser.GetAsync(file)).StatusCode.Should().Be(HttpStatusCode.NotFound, "Ed can no longer read the page in the zip");
        (await EdBrowser.BulkStatusAsync(result.Id)).DownloadUrl.Should().BeNull();
    }

    [Fact]
    public async Task A_bulk_action_and_its_zip_are_deleted_a_day_after_it_finished()
    {
        var mine = await app.Factory.CreateTextGuideAsync(Ed, "Kept for a day");
        var result = await EdBrowser.RunBulkAsync(app.Factory, new { action = "export", guideIds = new[] { mine }, format = "Markdown" });
        var key = (await app.Factory.BulkRowAsync(result.Id)).BlobKey!;

        await GuideData.ExecuteAsync(app.Factory, db => db.BulkActions.Where(a => a.Id == result.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.ExpiresUtc, DateTime.UtcNow.AddMinutes(-1)), Ct));
        (await EdBrowser.GetAsync(BulkActions.StatusPath(result.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await EdBrowser.GetAsync($"{BulkActions.StatusPath(result.Id)}/file")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var cleanup = scope.ServiceProvider.GetServices<IMaintenanceTask>().Single(t => t is BulkActionCleanupTask);
            await cleanup.RunAsync(Ct);
            (await scope.ServiceProvider.GetRequiredService<IBlobStore>().ExistsAsync(key, Ct)).Should().BeFalse();
        }

        (await GuideData.QueryAsync(app.Factory, db => db.BulkActions.AnyAsync(a => a.Id == result.Id, Ct))).Should().BeFalse();
        (await GuideData.QueryAsync(app.Factory, db => db.BulkActionItems.AnyAsync(i => i.BulkActionId == result.Id, Ct))).Should().BeFalse();
    }

    [Fact]
    public async Task A_bulk_action_whose_job_died_is_failed_by_the_clean_up_so_its_owner_can_start_another()
    {
        var mine = await app.Factory.CreateTextGuideAsync(Ed, "Stuck");
        var queued = await EdBrowser.QueueBulkAsync(new { action = "delete", guideIds = new[] { mine } });
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            await db.BulkActions.Where(a => a.Id == queued.Id).ExecuteUpdateAsync(set => set.SetProperty(a => a.UpdatedUtc, DateTime.UtcNow.AddHours(-2)), Ct);
            await db.Jobs.Where(j => j.Type == BulkActionJob.JobType && j.Status == JobStatus.Pending).ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, JobStatus.Failed), Ct);
        });

        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IMaintenanceTask>().Single(t => t is BulkActionCleanupTask).RunAsync(Ct);
        }

        var failed = await EdBrowser.BulkStatusAsync(queued.Id);
        (failed.Status, failed.FailureReason).Should().Be(("Failed", BulkActionService.GenericFailure));
        (await app.Factory.GuideRowAsync(mine)).DeletedUtc.Should().BeNull("the job never reached it");
        (await app.Factory.EventsAsync("bulk.finished")).Should().ContainSingle(e => e.Contains(queued.Id.ToString(), StringComparison.Ordinal) && e.Contains("\"Failed\"", StringComparison.Ordinal));
        (await EdBrowser.RunBulkAsync(app.Factory, new { action = "delete", guideIds = new[] { mine } })).Done.Should().Be(1);
    }

    private async Task<bool> ProcessOneAsync() =>
        await app.Factory.Services.GetRequiredService<JobProcessor>().ProcessNextAsync("test", Ct);

    private async Task EnqueueAsync(BulkActionJob job)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IJobQueue>().Enqueue(job);
        await scope.ServiceProvider.GetRequiredService<NabuDbContext>().SaveChangesAsync(Ct);
    }

    private static async Task<byte[]> DownloadAsync(TestBrowser browser, BulkActionDto result)
    {
        result.DownloadUrl.Should().NotBeNull(result.FailureReason);
        var download = await browser.GetAsync(result.DownloadUrl!);
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        return await download.Content.ReadAsByteArrayAsync(Ct);
    }
}
