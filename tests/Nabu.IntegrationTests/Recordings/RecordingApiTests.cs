using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Recordings;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using SkiaSharp;
using static Nabu.IntegrationTests.Recordings.Recorder;

namespace Nabu.IntegrationTests.Recordings;

/// <summary>CAP-08 (server side), GEN-01 to GEN-04, GEN-07 and PRV-01: from an uploaded recording to a guide.</summary>
public sealed class RecordingApiTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private const string PasswordSentinel = "Pa55-Sentinel-7d2e41";

    [Fact]
    public async Task A_recording_uploaded_by_the_extension_becomes_a_guide_with_highlighted_screenshots()
    {
        // GEN-05 is tested on its own below: here the screenshots stay whole, so every step has every size.
        await app.Factory.SetAutoZoomAsync(GuideFixture.Acme, on: false);
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var id = await StartAsync(ed, acme);
        await UploadAllAsync(
            ed,
            id,
            Navigate(1),
            Click(2, "New claim", "#new"),
            Click(3, "Amount", "#amount", tag: "input", inputType: "text"),
            Input(4, "Amount", "#amount", "42.50"),
            Click(5, "Submit expense", "#submit"));
        var uploads = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.Where(e => e.RecordingId == id).Select(e => e.ImageBlobKey!).ToListAsync(TestContext.Current.CancellationToken));

        var completed = await CompleteAsync(ed, id, 5);
        completed.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await completed.Content.ReadFromJsonAsync<RecordingDto>(TestContext.Current.CancellationToken))!.Status.Should().Be("Generating");
        (await GetAsync(ed, id)).Status.Should().Be("Generating");

        await app.Factory.RunJobsAsync();

        var recording = await GetAsync(ed, id);
        recording.Status.Should().Be("Complete");
        recording.GuideId.Should().Be(id, "the guide takes the recording's id so a retried job cannot create a second guide");
        recording.EditorUrl.Should().Be(new Uri($"https://nabu.test/guides/{id}/edit"));
        recording.GuideUrl.Should().Be(new Uri($"https://nabu.test/guides/{id}"));

        var guide = await ed.GetFromJsonAsync<JsonElement>($"/api/v1/guides/{id}", TestContext.Current.CancellationToken);
        guide.GetProperty("title").GetString().Should().Be("How to submit expense in Example");
        guide.GetProperty("sourceDomain").GetString().Should().Be("expenses.example.com");
        guide.GetProperty("status").GetString().Should().Be("Draft");
        var steps = guide.GetProperty("steps").EnumerateArray().ToList();
        steps.Select(s => s.GetProperty("instructionHtml").GetString()).Should().Equal(
            "<p>Go to <a href=\"https://expenses.example.com/claims\" rel=\"noopener noreferrer nofollow\" target=\"_blank\">Expenses</a></p>",
            "<p>Click the <strong>New claim</strong> button</p>",
            "<p>Type \"42.50\" into <strong>Amount</strong></p>",
            "<p>Click the <strong>Submit expense</strong> button</p>");
        steps.Select(s => s.GetProperty("actionType").GetString()).Should().Equal("Navigate", "Click", "Type", "Click");
        steps[2].GetProperty("typedValue").GetString().Should().Be("42.50");
        steps.Should().AllSatisfy(s => s.GetProperty("image").GetProperty("original").GetBoolean().Should().BeTrue());
        var highlight = steps[1].GetProperty("view").GetProperty("highlight");
        (highlight.GetProperty("x").GetInt32(), highlight.GetProperty("y").GetInt32(), highlight.GetProperty("width").GetInt32()).Should().Be((100, 50, 80));
        steps[0].GetProperty("view").GetProperty("highlight").ValueKind.Should().Be(JsonValueKind.Null, "navigation steps have no target");

        // GEN-07 and NFR-04: every size of every step was rendered by the background job (1280 px screenshots: 400, 800
        // and the full size).
        foreach (var stepId in steps.Select(s => s.GetProperty("id").GetGuid()))
        {
            var renditions = await app.Factory.RenditionsAsync(stepId);
            renditions.Select(r => r.Size).Should().BeEquivalentTo([400, 800, RenditionSizes.Full]);
            renditions.Should().AllSatisfy(r => r.Width.Should().Be(r.Size == RenditionSizes.Full ? 1280 : r.Size));
        }

        // The uploads are gone; the guide has its own copies.
        (await EventCountAsync(app.Factory, id)).Should().Be(0);
        var blobs = app.Factory.Services.GetRequiredService<IBlobStore>();
        foreach (var key in uploads)
        {
            (await blobs.ExistsAsync(key, TestContext.Current.CancellationToken)).Should().BeFalse(key);
        }

        // ADR 0027: stored by content, so the four identical screenshots are one file.
        var imageKeys = await GuideData.QueryAsync(app.Factory, db => db.Steps.Where(s => s.GuideId == id).Select(s => s.ImageBlobKey!).ToListAsync(TestContext.Current.CancellationToken));
        imageKeys.Should().HaveCount(4).And.AllSatisfy(k => k.Should().MatchRegex("^sha256/[0-9a-f]{64}\\.webp$"));
        imageKeys.Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task With_auto_zoom_each_screenshot_starts_cropped_to_what_was_clicked_and_the_original_is_kept()
    {
        // GEN-05 (ADR 0033): on, as it is for every new workspace.
        await app.Factory.SetAutoZoomAsync(GuideFixture.Acme, on: true);
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var recording = await RecordGuideAsync(
            app.Factory,
            ed,
            Click(1, "New claim", "#new"),
            Input(2, "Amount", "#amount", "42.50"),
            Navigate(3, PageUrl + "/2", "Claim 2"));
        var guideId = recording.GuideId!.Value;

        var guide = await ed.GetFromJsonAsync<JsonElement>($"/api/v1/guides/{guideId}", TestContext.Current.CancellationToken);
        var steps = guide.GetProperty("steps").EnumerateArray().ToList();
        steps.Select(s => s.GetProperty("actionType").GetString()).Should().Equal("Click", "Type", "Navigate");

        // The click and the typing are zoomed to their targets (StepView.ZoomToHighlight); the page itself has no
        // target and is shown whole. The highlight stays where it was.
        Rect(steps[0].GetProperty("view").GetProperty("crop")).Should().Be(new ImageRect(7, 0, 267, 150));
        Rect(steps[0].GetProperty("view").GetProperty("highlight")).Should().Be(new ImageRect(100, 50, 80, 30));
        Rect(steps[1].GetProperty("view").GetProperty("crop")).Should().Be(new ImageRect(0, 0, 587, 330));
        steps[2].GetProperty("view").GetProperty("crop").ValueKind.Should().Be(JsonValueKind.Null);

        // GEN-05 (ADR 0033, amended): the crop is also kept as the suggestion, so the editor can put it back.
        Rect(steps[0].GetProperty("view").GetProperty("suggestedCrop")).Should().Be(new ImageRect(7, 0, 267, 150));
        Rect(steps[1].GetProperty("view").GetProperty("suggestedCrop")).Should().Be(new ImageRect(0, 0, 587, 330));
        steps[2].GetProperty("view").GetProperty("suggestedCrop").ValueKind.Should().Be(JsonValueKind.Null);

        // The original is never changed: editors still get the whole screenshot, and the crop is only a layer.
        steps.Should().AllSatisfy(s => s.GetProperty("image").Should().Match<JsonElement>(i =>
            i.GetProperty("original").GetBoolean() && i.GetProperty("width").GetInt32() == 1280 && i.GetProperty("height").GetInt32() == 720));
        var originalUrl = TestBrowser.Location(await app.Browser(GuideFixture.Ed).GetAsync($"/guides/{guideId}/steps/{steps[0].GetProperty("id").GetGuid()}/editable"));
        SizeOf(await (await app.Browser(GuideFixture.Ed).GetAsync(originalUrl)).Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Should().Be((1280, 720));

        // Renditions follow the view (it is part of the image's source hash, ADR 0028): the background job rendered
        // the crops, and the library's thumbnail is the first step's crop.
        var first = await app.Factory.RenditionsAsync(steps[0].GetProperty("id").GetGuid());
        first.Should().ContainSingle().Which.Should().Match<ImageRendition>(r => r.Size == RenditionSizes.Full && r.Width == 267 && r.Height == 150);
        var second = await app.Factory.RenditionsAsync(steps[1].GetProperty("id").GetGuid());
        second.Select(r => (r.Size, r.Width)).Should().BeEquivalentTo([(400, 400), (RenditionSizes.Full, 587)]);
        var third = await app.Factory.RenditionsAsync(steps[2].GetProperty("id").GetGuid());
        third.Single(r => r.Size == RenditionSizes.Full).Width.Should().Be(1280);
        var thumbnail = TestBrowser.Location(await app.Browser(GuideFixture.Ed).GetAsync($"/guides/{guideId}/thumbnail"));
        SizeOf(await (await app.Browser(GuideFixture.Ed).GetAsync(thumbnail)).Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Should().Be((267, 150));

        // Readers see the zoom (IMG-02: enlarged to the width of the guide).
        var viewer = await app.Browser(GuideFixture.Ed).OpenAsync($"/guides/{guideId}");
        var image = viewer.QuerySelector("#step-1 img.step-image")!;
        (image.GetAttribute("width"), image.GetAttribute("height")).Should().Be(("267", "150"));
        image.ClassList.Should().Contain("is-zoomed");

        // Editors change or remove the suggested crop as any other (IMG-02); the whole screenshot comes back.
        var removed = await ed.PatchAsJsonAsync(
            $"/api/v1/guides/{guideId}/steps/{steps[0].GetProperty("id").GetGuid()}",
            new { rowVersion = steps[0].GetProperty("rowVersion").GetString(), view = new { highlight = new { x = 100, y = 50, width = 80, height = 30 } } },
            TestContext.Current.CancellationToken);
        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        var removedView = (await removed.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("step").GetProperty("view");
        removedView.GetProperty("crop").ValueKind.Should().Be(JsonValueKind.Null);
        Rect(removedView.GetProperty("suggestedCrop")).Should().Be(new ImageRect(7, 0, 267, 150), "a client that leaves the suggestion out does not remove it");
        await app.Factory.RunJobsAsync();
        (await app.Factory.RenditionsAsync(steps[0].GetProperty("id").GetGuid())).Single(r => r.Size == RenditionSizes.Full).Width.Should().Be(1280);
    }

    [Fact]
    public async Task Without_auto_zoom_screenshots_start_whole()
    {
        // GEN-05: off, as for workspaces that existed before v0.5 until an admin turns it on.
        await app.Factory.SetAutoZoomAsync(GuideFixture.Acme, on: false);
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var recording = await RecordGuideAsync(app.Factory, ed, Click(1, "New claim", "#new"));

        var step = (await ed.GetFromJsonAsync<JsonElement>($"/api/v1/guides/{recording.GuideId}", TestContext.Current.CancellationToken)).GetProperty("steps")[0];
        step.GetProperty("view").GetProperty("crop").ValueKind.Should().Be(JsonValueKind.Null);
        Rect(step.GetProperty("view").GetProperty("highlight")).Should().Be(new ImageRect(100, 50, 80, 30));
        (await app.Factory.RenditionsAsync(step.GetProperty("id").GetGuid())).Select(r => (r.Size, r.Width))
            .Should().BeEquivalentTo([(400, 400), (800, 800), (RenditionSizes.Full, 1280)]);

        // GEN-05 (ADR 0033, amended): the crop is suggested all the same, and not applied. The editor applies it as
        // the crop; a client cannot move the suggestion itself, which is generation's.
        var suggested = Rect(step.GetProperty("view").GetProperty("suggestedCrop"));
        suggested.Should().Be(new ImageRect(7, 0, 267, 150));
        var applied = await ed.PatchAsJsonAsync(
            $"/api/v1/guides/{recording.GuideId}/steps/{step.GetProperty("id").GetGuid()}",
            new
            {
                rowVersion = step.GetProperty("rowVersion").GetString(),
                view = new
                {
                    highlight = new { x = 100, y = 50, width = 80, height = 30 },
                    crop = new { x = 7, y = 0, width = 267, height = 150 },
                    suggestedCrop = new { x = 0, y = 0, width = 640, height = 360 },
                },
            },
            TestContext.Current.CancellationToken);
        applied.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = (await applied.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("step").GetProperty("view");
        Rect(view.GetProperty("crop")).Should().Be(suggested);
        Rect(view.GetProperty("suggestedCrop")).Should().Be(suggested);
        await app.Factory.RunJobsAsync();
        (await app.Factory.RenditionsAsync(step.GetProperty("id").GetGuid())).Single(r => r.Size == RenditionSizes.Full).Width.Should().Be(267);
    }

    [Fact]
    public async Task Password_values_appear_nowhere_not_in_the_database_files_logs_or_responses()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartAsync(ed);
        await UploadAllAsync(
            ed,
            id,
            Click(1, "Password", "#pw", tag: "input", inputType: "password"),
            Input(2, "Password", "#pw", PasswordSentinel, inputType: "password", text: PasswordSentinel),
            Input(3, "PIN", "#pin", PasswordSentinel + "-pin", autocomplete: "current-password"),
            Input(4, "Code", "#otp", PasswordSentinel + "-otp", autocomplete: "one-time-code"),
            Input(5, "Card", "#card", PasswordSentinel + "-masked", masked: true),
            Click(6, "Sign in", "#signin"));

        // Before generation: nothing stored.
        (await FindInDatabaseAsync(PasswordSentinel)).Should().BeEmpty();

        (await CompleteAsync(ed, id, 6)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
        var recording = await GetAsync(ed, id);
        recording.Status.Should().Be("Complete");
        var guide = await ed.GetStringAsync(new Uri($"/api/v1/guides/{id}", UriKind.Relative), TestContext.Current.CancellationToken);

        guide.Should().Contain("Enter your password in <strong>Password</strong>")
            .And.Contain("Enter your password in <strong>PIN</strong>")
            .And.Contain("Enter the one-time code in <strong>Code</strong>")
            .And.Contain("Enter your password in <strong>Card</strong>");
        guide.Should().NotContain(PasswordSentinel);
        (await FindInDatabaseAsync(PasswordSentinel)).Should().BeEmpty();
        FilesContaining(PasswordSentinel).Should().BeEmpty();
        app.Factory.Logs.AllText.Should().NotContain(PasswordSentinel);
    }

    [Fact]
    public async Task Retried_uploads_replace_the_step_and_its_screenshot()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartAsync(ed);
        await UploadAllAsync(ed, id, Click(1, "Draft label", "#a"));
        var first = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.SingleAsync(e => e.RecordingId == id, TestContext.Current.CancellationToken));

        (await UploadAsync(ed, id, Click(1, "Approve claim", "#a"), Screenshot(), eventAsFile: true)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var second = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.SingleAsync(e => e.RecordingId == id, TestContext.Current.CancellationToken));
        second.EventJson.Should().Contain("Approve claim");
        second.ImageBlobKey.Should().NotBe(first.ImageBlobKey);
        (await app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(first.ImageBlobKey!, TestContext.Current.CancellationToken)).Should().BeFalse();

        (await CompleteAsync(ed, id, 1)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
        var steps = await GuideData.QueryAsync(app.Factory, db => db.Steps.Where(s => s.GuideId == id).ToListAsync(TestContext.Current.CancellationToken));
        steps.Should().ContainSingle().Which.InstructionText.Should().Be("Click the Approve claim button");
        (await GetAsync(ed, id)).Should().Match<RecordingDto>(r => r.Status == "Complete" && r.GuideId == id);
    }

    [Fact]
    public async Task Missing_uploads_are_reported_when_completing()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartAsync(ed);
        await UploadAllAsync(ed, id, Click(1, "One", "#1"), Click(3, "Three", "#3"));

        var incomplete = await CompleteAsync(ed, id, 3);

        incomplete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await incomplete.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        problem.GetProperty("missingSequences").EnumerateArray().Select(e => e.GetInt32()).Should().Equal(2);
        (await GetAsync(ed, id)).Status.Should().Be("Uploading");

        await UploadAllAsync(ed, id, Click(2, "Two", "#2"));
        (await CompleteAsync(ed, id, 3)).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Completing_twice_queues_one_generation_and_later_uploads_are_refused()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartAsync(ed);
        await UploadAllAsync(ed, id, Click(1, "Save", "#save"));

        (await CompleteAsync(ed, id)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await CompleteAsync(ed, id)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var jobs = await GuideData.QueryAsync(app.Factory, db => db.Jobs.CountAsync(j => j.Type == GenerateGuideJob.JobType && j.PayloadJson.Contains(id.ToString()), TestContext.Current.CancellationToken));
        jobs.Should().Be(1);

        var late = await UploadAsync(ed, id, Click(2, "Late", "#late"), Screenshot());
        late.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await EventCountAsync(app.Factory, id)).Should().Be(1);

        await app.Factory.RunJobsAsync();
        (await CompleteAsync(ed, id)).StatusCode.Should().Be(HttpStatusCode.Conflict, "a finished recording cannot be completed again");
    }

    [Fact]
    public async Task Invalid_events_and_images_are_refused_with_the_field_at_fault()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartAsync(ed);

        await AssertInvalidAsync(await UploadAsync(ed, id, null, Screenshot()), "event");
        await AssertInvalidAsync(await UploadAsync(ed, id, "{\"version\":1,\"sequence\":1,\"type\":\"hover\"}"), "event");
        await AssertInvalidAsync(await UploadAsync(ed, id, Click(1, "Save", "#save"), Encoding.UTF8.GetBytes("<svg onload=alert(1)>")), "image");
        await AssertInvalidAsync(await CompleteAsync(ed, id), "eventCount");
        await AssertInvalidAsync(await CompleteAsync(ed, id, 0), "eventCount");

        using var json = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/recordings/{id}/steps") { Content = JsonContent.Create(Click(1, "Save", "#save")) };
        (await ed.SendAsync(json, TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await EventCountAsync(app.Factory, id)).Should().Be(0);
    }

    [Fact]
    public async Task A_recording_of_only_noise_fails_with_a_reason_and_keeps_nothing()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartAsync(ed);
        await UploadAllAsync(ed, id, BlankClick(1), BlankClick(2));

        (await CompleteAsync(ed, id, 2)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();

        var recording = await GetAsync(ed, id);
        recording.Status.Should().Be("Failed");
        recording.FailureReason.Should().StartWith("No steps were recorded");
        recording.GuideId.Should().BeNull();
        (await EventCountAsync(app.Factory, id)).Should().Be(0);
        (await GuideData.QueryAsync(app.Factory, db => db.Guides.AnyAsync(g => g.Id == id, TestContext.Current.CancellationToken))).Should().BeFalse();
    }

    [Fact]
    public async Task A_person_demoted_before_generation_gets_no_guide()
    {
        using var nia = await app.BearerAsync(GuideFixture.Nia);
        var id = await StartAsync(nia);
        await UploadAllAsync(nia, id, Click(1, "Save", "#save"));
        (await CompleteAsync(nia, id, 1)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await app.Factory.SetRoleAsync(GuideFixture.Acme, GuideFixture.Nia, WorkspaceRole.Viewer);
        try
        {
            await app.Factory.RunJobsAsync();

            var recording = await GuideData.QueryAsync(app.Factory, db => db.Recordings.SingleAsync(r => r.Id == id, TestContext.Current.CancellationToken));
            recording.Status.Should().Be(RecordingStatus.Failed);
            recording.FailureReason.Should().Be("You can no longer create guides in this workspace.");
            (await GuideData.QueryAsync(app.Factory, db => db.Guides.AnyAsync(g => g.Id == id, TestContext.Current.CancellationToken))).Should().BeFalse();
            (await GetRecordingStatusAsync(nia, id)).Should().Be(HttpStatusCode.NotFound, "a viewer cannot see recordings");
        }
        finally
        {
            await app.Factory.SetRoleAsync(GuideFixture.Acme, GuideFixture.Nia, WorkspaceRole.Editor);
        }
    }

    [Fact]
    public async Task Viewers_cannot_start_recordings_and_nobody_can_record_into_another_workspace()
    {
        using var vic = await app.BearerAsync(GuideFixture.Vic);
        (await SendStartAsync(vic)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var globex = await app.Factory.WorkspaceIdAsync(GuideFixture.Globex);
        (await SendStartAsync(ed, globex)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await GuideData.QueryAsync(app.Factory, db => db.Recordings.AnyAsync(r => r.WorkspaceId == globex, TestContext.Current.CancellationToken))).Should().BeFalse();
    }

    [Fact]
    public async Task Browser_cookie_calls_need_the_antiforgery_token_and_bearer_calls_do_not()
    {
        var browser = app.Browser(GuideFixture.Eve);
        (await SendStartAsync(browser.Client)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var token = await browser.AntiforgeryTokenAsync();
        var start = await SendStartAsync(browser.Client, antiforgery: token);
        start.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await start.Content.ReadFromJsonAsync<RecordingDto>(TestContext.Current.CancellationToken))!.Id;

        (await UploadAsync(browser.Client, id, Click(1, "Save", "#save"), Screenshot())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CompleteAsync(browser.Client, id, 1)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await EventCountAsync(app.Factory, id)).Should().Be(0);

        (await UploadAsync(browser.Client, id, Click(1, "Save", "#save"), Screenshot(), token)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CompleteAsync(browser.Client, id, 1, token)).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Abandoned_uploads_and_leftovers_are_cleaned_up()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var abandoned = await StartAsync(ed);
        await UploadAllAsync(ed, abandoned, Click(1, "Save", "#save"));
        var abandonedKey = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.Where(e => e.RecordingId == abandoned).Select(e => e.ImageBlobKey!).SingleAsync(TestContext.Current.CancellationToken));
        var recent = await StartAsync(ed);
        await UploadAllAsync(ed, recent, Click(1, "Save", "#save"));
        var stuck = await StartAsync(ed);
        await UploadAllAsync(ed, stuck, Click(1, "Save", "#save"));
        (await CompleteAsync(ed, stuck, 1)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            var past = DateTime.UtcNow.AddDays(-2);
            await db.Recordings.Where(r => r.Id == abandoned || r.Id == stuck)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.StartedUtc, past).SetProperty(r => r.CompletedUtc, past), TestContext.Current.CancellationToken);
            await db.Jobs.Where(j => j.Type == GenerateGuideJob.JobType && j.PayloadJson.Contains(stuck.ToString()))
                .ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, JobStatus.Failed), TestContext.Current.CancellationToken);
        });

        await RunCleanupAsync();

        (await GuideData.QueryAsync(app.Factory, db => db.Recordings.AnyAsync(r => r.Id == abandoned, TestContext.Current.CancellationToken))).Should().BeFalse();
        (await app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(abandonedKey, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await GetAsync(ed, recent)).Status.Should().Be("Uploading");
        (await EventCountAsync(app.Factory, recent)).Should().Be(1);

        // A generation whose job died is marked failed; its screenshots are kept a week, to try it again (NFR-08).
        var failed = await GetAsync(ed, stuck);
        failed.Status.Should().Be("Failed");
        failed.FailureReason.Should().Be(GenerateGuideJobHandler.GenericFailure);
        (await EventCountAsync(app.Factory, stuck)).Should().Be(1);

        await GuideData.ExecuteAsync(app.Factory, async db => await db.Recordings.Where(r => r.Id == stuck)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.CompletedUtc, DateTime.UtcNow - RecordingCleanupTask.KeepFailedFor - TimeSpan.FromHours(1)), TestContext.Current.CancellationToken));
        await RunCleanupAsync();
        (await EventCountAsync(app.Factory, stuck)).Should().Be(0);
    }

    private async Task RunCleanupAsync()
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        foreach (var task in scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<RecordingCleanupTask>())
        {
            await task.RunAsync(TestContext.Current.CancellationToken);
        }
    }

    private static async Task<HttpStatusCode> GetRecordingStatusAsync(HttpClient client, Guid id) =>
        (await client.GetAsync(new Uri($"/api/v1/recordings/{id}", UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode;

    private static async Task AssertInvalidAsync(HttpResponseMessage response, string field)
    {
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue(body);
    }

    /// <summary>Every text column of every table that contains <paramref name="needle"/>.</summary>
    private async Task<List<string>> FindInDatabaseAsync(string needle)
    {
        var columns = await GuideData.QueryAsync(app.Factory, db => db.Database.SqlQueryRaw<ColumnRef>(
                """
                SELECT c.TABLE_SCHEMA AS [Schema], c.TABLE_NAME AS [Table], c.COLUMN_NAME AS [Column]
                FROM INFORMATION_SCHEMA.COLUMNS c
                JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
                WHERE t.TABLE_TYPE = 'BASE TABLE' AND c.DATA_TYPE IN ('nvarchar', 'varchar', 'nchar', 'char', 'ntext', 'text')
                """)
            .ToListAsync(TestContext.Current.CancellationToken));
        columns.Should().Contain(c => c.Table == "Steps" && c.Column == "TypedValue");

        var hits = new List<string>();
        foreach (var c in columns)
        {
            var sql = $"SELECT COUNT(*) AS [Value] FROM [{c.Schema}].[{c.Table}] WHERE CAST([{c.Column}] AS nvarchar(max)) LIKE {{0}}";
            var count = await GuideData.QueryAsync(app.Factory, db => db.Database.SqlQueryRaw<int>(sql, $"%{needle}%").SingleAsync(TestContext.Current.CancellationToken));
            if (count > 0)
            {
                hits.Add($"{c.Table}.{c.Column}");
            }
        }

        return hits;
    }

    private List<string> FilesContaining(string needle)
    {
        var bytes = Encoding.UTF8.GetBytes(needle);
        return Directory.Exists(app.Factory.BlobRoot)
            ? [.. Directory.EnumerateFiles(app.Factory.BlobRoot, "*", SearchOption.AllDirectories).Where(f => File.ReadAllBytes(f).AsSpan().IndexOf(bytes) >= 0)]
            : [];
    }

    private static ImageRect Rect(JsonElement r) =>
        new(r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32(), r.GetProperty("width").GetInt32(), r.GetProperty("height").GetInt32());

    private static (int Width, int Height) SizeOf(byte[] image)
    {
        using var bitmap = SKBitmap.Decode(image);
        return (bitmap.Width, bitmap.Height);
    }

    internal sealed record ColumnRef(string Schema, string Table, string Column);
}
