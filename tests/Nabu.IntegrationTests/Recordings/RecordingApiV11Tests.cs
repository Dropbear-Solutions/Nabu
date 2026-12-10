using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Recordings;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using SkiaSharp;
using static Nabu.IntegrationTests.Recordings.Recorder;

namespace Nabu.IntegrationTests.Recordings;

/// <summary>
/// Recording API v1.1 (ADR 0045; NFR-06, NFR-07, CAP-09): steps carry the id the client gave them when they were
/// captured and their order; uploads are idempotent per id; large screenshots go up in chunks that resume from the
/// received offset; starting is idempotent per client id; the source is browser, desktop is reserved. The v0.1 calls
/// are covered, unchanged, by <see cref="RecordingApiTests"/>.
/// </summary>
public sealed class RecordingApiV11Tests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private const int Chunk = 1024 * 1024;
    private const string PasswordSentinel = "Pa55-Sentinel-v11-5b2c";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_server_says_it_speaks_recording_api_v1_1()
    {
        using var anonymous = new TestBrowser(app.Factory);
        var info = await anonymous.Client.GetFromJsonAsync<JsonElement>(new Uri("/api/v1/server-info", UriKind.Relative), Token);

        info.GetProperty("apiVersion").GetInt32().Should().Be(1, "the major version stays the /api/v1 in every address");
        info.GetProperty("apiMinorVersion").GetInt32().Should().BeGreaterThanOrEqualTo(1, "1 is recording API v1.1; later additions count on from it");
    }

    [Fact]
    public async Task Steps_uploaded_by_client_id_in_any_order_become_a_guide_in_the_order_they_were_captured()
    {
        await app.Factory.SetAutoZoomAsync(GuideFixture.Acme, on: false);
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);
        var (open, type, submit) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        // Orders have gaps (a step deleted while recording) and arrive out of order (a retried upload).
        (await PutStepAsync(ed, id, submit, V2(Click(3, "Submit claim", "#submit"), order: 30), Screenshot())).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = await PutStepAsync(ed, id, open, V2(Navigate(1), order: 10), Screenshot());
        (await PutStepAsync(ed, id, type, V2(Input(2, "Amount", "#amount", "42.50"), order: 20), Screenshot())).StatusCode.Should().Be(HttpStatusCode.OK);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var step = await first.Content.ReadFromJsonAsync<JsonElement>(Token);
        (step.GetProperty("id").GetGuid(), step.GetProperty("order").GetInt32(), step.GetProperty("hasImage").GetBoolean()).Should().Be((open, 10, true));

        var rows = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.Where(e => e.RecordingId == id).OrderBy(e => e.Sequence).ToListAsync(Token));
        rows.Select(r => (r.ClientId, r.Sequence)).Should().Equal((open, 10), (type, 20), (submit, 30));

        (await CompleteV11Async(ed, id, open, type, submit)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();

        var recording = await GetAsync(ed, id);
        recording.Status.Should().Be("Complete");
        var steps = await GuideData.QueryAsync(app.Factory, db => db.Steps.Where(s => s.GuideId == id && s.Kind == StepKind.Step).OrderBy(s => s.SortOrder).Select(s => s.InstructionText).ToListAsync(Token));
        steps.Should().Equal("Go to Expenses", "Type \"42.50\" into Amount", "Click the Submit claim button");
    }

    [Fact]
    public async Task Starting_again_with_the_same_client_id_returns_the_same_recording()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var clientId = Guid.NewGuid();

        var created = await SendStartV11Async(ed, new { source = "browser", clientId });
        var again = await SendStartV11Async(ed, new { source = "browser", clientId });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        again.StatusCode.Should().Be(HttpStatusCode.OK, "the answer to the first start was lost; this is the same recording");
        var first = (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        var second = await again.Content.ReadFromJsonAsync<JsonElement>(Token);
        second.GetProperty("id").GetGuid().Should().Be(first);
        second.GetProperty("source").GetString().Should().Be("Browser");
        (await GuideData.QueryAsync(app.Factory, db => db.Recordings.CountAsync(r => r.ClientId == clientId, Token))).Should().Be(1);

        // The same id belongs to one person: Eve's start with it is a recording of her own.
        using var eve = await app.BearerAsync(GuideFixture.Eve);
        var hers = await SendStartV11Async(eve, new { source = "browser", clientId });
        hers.StatusCode.Should().Be(HttpStatusCode.Created);
        (await hers.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid().Should().NotBe(first);
    }

    [Fact]
    public async Task Browser_and_desktop_are_the_only_sources()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);

        // DSK-06: the desktop recorder's source is taken on every server since v1.0 (no Features:DesktopUpload).
        var desktop = await SendStartV11Async(ed, new { source = "desktop", clientId = Guid.NewGuid() });
        var other = await SendStartV11Async(ed, new { source = "phone", clientId = Guid.NewGuid() });

        desktop.StatusCode.Should().Be(HttpStatusCode.Created);
        await AssertInvalidAsync(other, "source");
        var sources = await GuideData.QueryAsync(app.Factory, db => db.Recordings.Select(r => r.Source).Distinct().ToListAsync(Token));
        sources.Should().BeSubsetOf([RecordingSource.Browser, RecordingSource.Desktop]);
    }

    [Fact]
    public async Task Uploading_a_step_again_is_idempotent_per_client_id_and_keeps_its_order()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);
        var save = Guid.NewGuid();

        (await PutStepAsync(ed, id, save, V2(Click(1, "Draft label", "#save"), order: 5), Screenshot())).StatusCode.Should().Be(HttpStatusCode.OK);
        var firstKey = await ImageKeyAsync(id, save);
        (await PutStepAsync(ed, id, save, V2(Click(1, "Save claim", "#save"), order: 5), Screenshot())).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.Where(e => e.RecordingId == id).ToListAsync(Token));
        rows.Should().ContainSingle().Which.EventJson.Should().Contain("Save claim");
        rows[0].ImageBlobKey.Should().NotBe(firstKey);
        (await app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(firstKey!, Token)).Should().BeFalse("the replaced screenshot is deleted");

        // Sent again without a screenshot, the step has none.
        (await PutStepAsync(ed, id, save, V2(Click(1, "Save claim", "#save"), order: 5))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ImageKeyAsync(id, save)).Should().BeNull();

        // A step keeps its order, and an order belongs to one step.
        (await PutStepAsync(ed, id, save, V2(Click(1, "Save claim", "#save"), order: 6))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PutStepAsync(ed, id, Guid.NewGuid(), V2(Click(2, "Other", "#other"), order: 5))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await EventCountAsync(app.Factory, id)).Should().Be(1);
    }

    [Fact]
    public async Task A_large_screenshot_goes_up_in_chunks_that_resume_from_the_received_offset()
    {
        await app.Factory.SetAutoZoomAsync(GuideFixture.Acme, on: false);
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);
        var step = Guid.NewGuid();
        var image = NoisePng(1100, 800);
        image.Length.Should().BeGreaterThan(2 * Chunk, "the screenshot should need three chunks");

        var announced = await PutStepAsync(ed, id, step, V2(Click(1, "Approve claim", "#approve"), order: 1), imageBytes: image.Length);
        announced.StatusCode.Should().Be(HttpStatusCode.OK);
        (await announced.Content.ReadFromJsonAsync<JsonElement>(Token)).Should().Match<JsonElement>(s =>
            !s.GetProperty("hasImage").GetBoolean() && s.GetProperty("imageBytes").GetInt64() == image.Length && s.GetProperty("receivedBytes").GetInt64() == 0);

        (await ChunkAsync(ed, id, step, image, 0)).Should().Be((HttpStatusCode.OK, Chunk, false));

        // A chunk after a gap is refused with where to continue; a chunk that already arrived is accepted again.
        (await ChunkAsync(ed, id, step, image, 2 * Chunk)).Should().Be((HttpStatusCode.Conflict, Chunk, false));
        (await ChunkAsync(ed, id, step, image, 0)).Should().Be((HttpStatusCode.OK, Chunk, false));

        // Completing now names the step whose screenshot is still arriving.
        var early = await CompleteV11Async(ed, id, step);
        early.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await early.Content.ReadFromJsonAsync<JsonElement>(Token);
        problem.GetProperty("missingImageStepIds").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(step);
        problem.GetProperty("missingStepIds").GetArrayLength().Should().Be(0);

        // After an interruption the step is sent again with the same size: what arrived is kept, and the upload resumes.
        var resumed = await PutStepAsync(ed, id, step, V2(Click(1, "Approve claim", "#approve"), order: 1), imageBytes: image.Length);
        (await resumed.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("receivedBytes").GetInt64().Should().Be(Chunk);
        long start = Chunk;
        while (start + Chunk < image.Length)
        {
            (await ChunkAsync(ed, id, step, image, start)).Should().Be((HttpStatusCode.OK, start + Chunk, false));
            start += Chunk;
        }

        (await ChunkAsync(ed, id, step, image, start)).Should().Be((HttpStatusCode.OK, image.Length, true));

        // Then the screenshot is checked and stored as one sent whole; its chunks are gone.
        var row = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.SingleAsync(e => e.RecordingId == id && e.ClientId == step, Token));
        (row.ImageWidth, row.ImageHeight).Should().Be((1100, 800));
        row.ImageBlobKey.Should().EndWith(".webp");
        (await PartsAsync(id)).Should().BeEmpty();

        // The last chunk again (its answer was lost): nothing changes.
        (await ChunkAsync(ed, id, step, image, start)).Should().Be((HttpStatusCode.OK, image.Length, true));

        (await CompleteV11Async(ed, id, step)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
        var guideStep = await GuideData.QueryAsync(app.Factory, db => db.Steps.SingleAsync(s => s.GuideId == id && s.Kind == StepKind.Step, Token));
        (guideStep.ImageWidth, guideStep.ImageHeight).Should().Be((1100, 800));
        guideStep.InstructionText.Should().Be("Click the Approve claim button");
    }

    [Fact]
    public async Task Chunks_that_are_not_an_image_are_refused_and_the_screenshot_starts_again()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);
        var step = Guid.NewGuid();
        var notAnImage = Encoding.UTF8.GetBytes("<svg onload=alert(1)>" + new string('x', 3000));

        (await PutStepAsync(ed, id, step, V2(Click(1, "Save", "#save"), order: 1), imageBytes: notAnImage.Length)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutChunkAsync(ed, id, step, notAnImage, 0, 2000)).StatusCode.Should().Be(HttpStatusCode.OK);
        var last = await PutChunkAsync(ed, id, step, notAnImage, 2000, notAnImage.Length - 2000);

        await AssertInvalidAsync(last, "image");
        var row = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.SingleAsync(e => e.RecordingId == id && e.ClientId == step, Token));
        (row.ImageBlobKey, row.ImageReceivedBytes).Should().Be((null, 0L));
        (await PartsAsync(id)).Should().BeEmpty();
    }

    [Fact]
    public async Task Malformed_chunks_and_chunks_for_unknown_steps_are_refused()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);
        var step = Guid.NewGuid();
        var image = Screenshot();

        (await PutChunkAsync(ed, id, step, image, 0, 100)).StatusCode.Should().Be(HttpStatusCode.Conflict, "the step must be sent with the size of its screenshot first");
        (await PutStepAsync(ed, id, step, V2(Click(1, "Save", "#save"), order: 1), imageBytes: image.Length + 1)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutChunkAsync(ed, id, step, image, 0, 100)).StatusCode.Should().Be(HttpStatusCode.Conflict, "the announced size differs");

        using var noRange = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/recordings/{id}/steps/{step}/image") { Content = new ByteArrayContent(image) };
        await AssertInvalidAsync(await ed.SendAsync(noRange, Token), "Content-Range");

        // Both a screenshot and an announcement, or an announcement that is too large.
        await AssertInvalidAsync(await PutStepAsync(ed, id, step, V2(Click(1, "Save", "#save"), order: 1), image, imageBytes: image.Length), "image");
        await AssertInvalidAsync(await PutStepAsync(ed, id, step, V2(Click(1, "Save", "#save"), order: 1), imageBytes: RecordingService.MaxImageBytes + 1), "image");
    }

    [Fact]
    public async Task Completing_with_step_ids_reports_missing_steps_and_leaves_out_steps_not_listed()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);
        var (kept, dropped, missing) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        (await PutStepAsync(ed, id, kept, V2(Click(1, "Keep me", "#keep"), order: 1), Screenshot())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutStepAsync(ed, id, dropped, V2(Click(2, "Not me", "#drop"), order: 2), Screenshot())).StatusCode.Should().Be(HttpStatusCode.OK);
        var droppedKey = await ImageKeyAsync(id, dropped);

        var incomplete = await CompleteV11Async(ed, id, kept, missing);
        incomplete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await incomplete.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("missingStepIds").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(missing);
        (await GetAsync(ed, id)).Status.Should().Be("Uploading");

        await AssertInvalidAsync(await CompleteV11Async(ed, id, kept, kept), "stepIds");
        using (var both = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/recordings/{id}/complete") { Content = JsonContent.Create(new { eventCount = 1, stepIds = new[] { kept } }) })
        {
            await AssertInvalidAsync(await ed.SendAsync(both, Token), "stepIds");
        }

        (await CompleteV11Async(ed, id, kept)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(droppedKey!, Token)).Should().BeFalse();
        await app.Factory.RunJobsAsync();
        var steps = await GuideData.QueryAsync(app.Factory, db => db.Steps.Where(s => s.GuideId == id && s.Kind == StepKind.Step).Select(s => s.InstructionText).ToListAsync(Token));
        steps.Should().Equal("Click the Keep me button");
    }

    [Fact]
    public async Task Each_api_version_takes_only_its_own_event_format()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);

        // v0.1 steps are format version 1, numbered by sequence; the newer kinds of event need version 2.
        await AssertInvalidAsync(await UploadAsync(ed, id, V2(Click(1, "Save", "#save"), order: 1), Screenshot()), "event");
        await AssertInvalidAsync(await UploadAsync(ed, id, KeyPress(1, "S", ctrl: true), Screenshot()), "event");
        await AssertInvalidAsync(await PutStepAsync(ed, id, Guid.NewGuid(), Click(1, "Save", "#save"), Screenshot()), "event");
        await AssertInvalidAsync(await PutStepAsync(ed, id, Guid.NewGuid(), V2(Click(1, "Save", "#save"), order: 0)), "event");
        (await EventCountAsync(app.Factory, id)).Should().Be(0);
    }

    [Fact]
    public async Task Key_presses_tab_switches_and_screenshots_on_request_become_steps_but_never_a_key_pressed_in_a_password_field()
    {
        await app.Factory.SetAutoZoomAsync(GuideFixture.Acme, on: false);
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);
        var steps = new (object Event, byte[]? Image)[]
        {
            (V2(Navigate(1), order: 1), Screenshot()),
            (V2(Input(2, "Password", "#pw", null, inputType: "password", masked: true), order: 2), Screenshot()),
            // PRV-01: a key pressed in a password field is never kept, whatever the client sends.
            (PasswordKeyPress(order: 3), Screenshot()),
            (V2Event(4, "keyPress", new { keys = new { key = "s", ctrl = true }, target = new { tag = "body" } }), Screenshot()),
            // CAP-26: Enter that submitted a form from a text field.
            (V2Event(5, "keyPress", new { keys = new { key = "Enter" }, submits = true, target = new { tag = "input", inputType = "search", label = "Search", selector = "#q" } }), Screenshot()),
            (V2Event(6, "switchTab", new { url = "https://reports.example.com/q4", title = "Q4 report" }), Screenshot()),
            (V2Event(7, "screenshot", new { url = "https://reports.example.com/q4", title = "Q4 report" }), Screenshot()),
        };
        var ids = new List<Guid>();
        foreach (var (e, image) in steps)
        {
            var stepId = Guid.NewGuid();
            ids.Add(stepId);
            var response = await PutStepAsync(ed, id, stepId, e, image);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
        }

        (await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.Where(e => e.RecordingId == id).Select(e => e.EventJson).ToListAsync(Token)))
            .Should().NotContain(json => json.Contains(PasswordSentinel, StringComparison.Ordinal));
        (await CompleteV11Async(ed, id, [.. ids])).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();

        var guide = await GuideData.QueryAsync(app.Factory, db => db.Steps.Where(s => s.GuideId == id && s.Kind == StepKind.Step).OrderBy(s => s.SortOrder).ToListAsync(Token));
        guide.Select(s => s.InstructionText).Should().Equal(
            "Go to Expenses",
            "Enter your password in Password",
            "Press Ctrl+S",
            "Press Enter to submit",
            "Switch to tab: Q4 report",
            "Look at Q4 report");
        guide.Select(s => s.ActionType).Should().Equal(StepActionType.Navigate, StepActionType.Type, StepActionType.KeyPress, StepActionType.KeyPress, StepActionType.SwitchTab, StepActionType.Screenshot);
        guide[5].NeedsReview.Should().BeTrue("only the person knows why they took the screenshot");
        guide.Should().AllSatisfy(s => s.ImageBlobKey.Should().NotBeNull());
        (await GuideData.QueryAsync(app.Factory, db => db.Steps.AnyAsync(s => s.InstructionHtml.Contains(PasswordSentinel), Token))).Should().BeFalse();
        app.Factory.Logs.AllText.Should().NotContain(PasswordSentinel);
    }

    [Fact]
    public async Task A_click_into_a_frame_the_extension_could_not_reach_is_a_step_the_editor_asks_to_check()
    {
        // CAP-14 (ADR 0076): the note travels with the step's target and comes back from the guide API.
        await app.Factory.SetAutoZoomAsync(GuideFixture.Acme, on: false);
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);
        var frame = V2Event(2, "click", new
        {
            frameNotReached = true,
            target = new { tag = "iframe", label = "Card details", selector = "#card", boundingBox = new { x = 100, y = 200, width = 400, height = 300 } },
        });
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        (await PutStepAsync(ed, id, ids[0], V2(Navigate(1), order: 1), Screenshot())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutStepAsync(ed, id, ids[1], frame, Screenshot())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CompleteV11Async(ed, id, ids)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();

        var steps = (await ed.GetFromJsonAsync<JsonElement>($"/api/v1/guides/{id}", Token)).GetProperty("steps").EnumerateArray().ToList();
        steps.Select(s => s.GetProperty("frameNotReached").GetBoolean()).Should().Equal(false, true);
        steps[1].GetProperty("needsReview").GetBoolean().Should().BeTrue();
        steps[1].GetProperty("instructionHtml").GetString().Should().Be("<p>Click <strong>Card details</strong></p>");
    }

    [Fact]
    public async Task Uploads_abandoned_part_way_through_a_screenshot_are_cleaned_up()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartV11Async(ed);
        var step = Guid.NewGuid();
        var image = NoisePng(900, 700);
        (await PutStepAsync(ed, id, step, V2(Click(1, "Save", "#save"), order: 1), imageBytes: image.Length)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ChunkAsync(ed, id, step, image, 0)).Should().Be((HttpStatusCode.OK, Chunk, false));
        (await PartsAsync(id)).Should().ContainSingle();

        await GuideData.ExecuteAsync(app.Factory, db => db.Recordings.Where(r => r.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.StartedUtc, DateTime.UtcNow.AddDays(-2)), Token));
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            foreach (var task in scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<RecordingCleanupTask>())
            {
                await task.RunAsync(Token);
            }
        }

        (await GuideData.QueryAsync(app.Factory, db => db.Recordings.AnyAsync(r => r.Id == id, Token))).Should().BeFalse();
        (await PartsAsync(id)).Should().BeEmpty();
    }

    [Fact]
    public async Task Browser_cookie_calls_to_the_new_endpoints_need_the_antiforgery_token()
    {
        var browser = app.Browser(GuideFixture.Eve);
        var token = await browser.AntiforgeryTokenAsync();
        var start = await Recorder.SendStartAsync(browser.Client, antiforgery: token);
        var id = (await start.Content.ReadFromJsonAsync<RecordingDto>(Token))!.Id;
        var step = Guid.NewGuid();
        var image = Screenshot();

        (await PutStepAsync(browser.Client, id, step, V2(Click(1, "Save", "#save"), order: 1), imageBytes: image.Length)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PutStepAsync(browser.Client, id, step, V2(Click(1, "Save", "#save"), order: 1), imageBytes: image.Length, antiforgery: token)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutChunkAsync(browser.Client, id, step, image, 0, image.Length)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PutChunkAsync(browser.Client, id, step, image, 0, image.Length, token)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static Dictionary<string, object?> KeyPress(int sequence, string key, bool ctrl) => new()
    {
        ["version"] = 1,
        ["sequence"] = sequence,
        ["type"] = "keyPress",
        ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        ["devicePixelRatio"] = 1,
        ["keys"] = new { key, ctrl },
    };

    /// <summary>A version 2 event of <paramref name="type"/> with extra properties.</summary>
    private static Dictionary<string, object?> V2Event(int order, string type, object extra)
    {
        var result = new Dictionary<string, object?>
        {
            ["version"] = 2,
            ["order"] = order,
            ["type"] = type,
            ["timestamp"] = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero).AddSeconds(order * 5).ToString("O"),
            ["url"] = PageUrl,
            ["title"] = "Expenses",
            ["viewport"] = new { width = 1280, height = 720 },
            ["devicePixelRatio"] = 1,
        };
        foreach (var property in JsonSerializer.SerializeToElement(extra).EnumerateObject())
        {
            result[property.Name] = property.Value;
        }

        return result;
    }

    private static Dictionary<string, object?> PasswordKeyPress(int order) => V2Event(order, "keyPress", new
    {
        keys = new { key = PasswordSentinel, alt = true },
        masked = true,
        target = new { tag = "input", inputType = "password", label = "Password", text = PasswordSentinel, selector = "#pw" },
    });

    /// <summary>Uploads the chunk of at most 1 MB that starts at <paramref name="start"/>; returns the status, received bytes and whether it is complete.</summary>
    private static async Task<(HttpStatusCode Status, long Received, bool Complete)> ChunkAsync(HttpClient client, Guid recordingId, Guid stepId, byte[] image, long start)
    {
        var response = await PutChunkAsync(client, recordingId, stepId, image, start, (int)Math.Min(Chunk, image.Length - start));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        var complete = body.TryGetProperty("complete", out var done) && done.GetBoolean();
        return (response.StatusCode, body.GetProperty("receivedBytes").GetInt64(), complete);
    }

    private Task<string?> ImageKeyAsync(Guid recordingId, Guid stepId) =>
        GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.Where(e => e.RecordingId == recordingId && e.ClientId == stepId).Select(e => e.ImageBlobKey).SingleAsync(Token));

    /// <summary>The chunks of screenshots still arriving for a recording.</summary>
    private async Task<List<string>> PartsAsync(Guid recordingId)
    {
        var parts = new List<string>();
        await foreach (var blob in app.Factory.Services.GetRequiredService<IBlobStore>().ListAsync($"recordings/{recordingId:N}/parts/", Token))
        {
            parts.Add(blob.Key);
        }

        return parts;
    }

    /// <summary>A PNG of random pixels, which does not compress: the size of a high-resolution screenshot.</summary>
    private static byte[] NoisePng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var pixels = System.Security.Cryptography.RandomNumberGenerator.GetBytes(width * height * 4);
        for (var i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
        }

        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static async Task AssertInvalidAsync(HttpResponseMessage response, string field)
    {
        var body = await response.Content.ReadAsStringAsync(Token);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue(body);
    }
}
