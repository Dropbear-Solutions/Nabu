using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Privacy;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Guides;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// Class fixture for version tests, with a clock the tests move. Workspace "Versions": Olive (Owner), Ed and Eve
/// (Editors), Vic (Viewer).
/// </summary>
public sealed class VersionFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Workspace = "Versions";
    public const string Olive = "olive@versions.example";
    public const string Ed = "ed@versions.example";
    public const string Eve = "eve@versions.example";
    public const string Vic = "vic@versions.example";

    private readonly Dictionary<string, TestBrowser> _browsers = [];

    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public TestBrowser Browser(string email) => _browsers[email];

    public async ValueTask InitializeAsync()
    {
        Factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(Clock));
        var owner = new TestBrowser(Factory);
        await owner.SetupOwnerAsync(Factory, Olive, Workspace);
        _browsers[Olive] = owner;
        _browsers[Ed] = await owner.AddMemberAsync(Factory, Ed, WorkspaceRole.Editor);
        _browsers[Eve] = await owner.AddMemberAsync(Factory, Eve, WorkspaceRole.Editor);
        _browsers[Vic] = await owner.AddMemberAsync(Factory, Vic, WorkspaceRole.Viewer);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        await Factory.DisposeAsync();
    }
}

/// <summary>
/// EDT-12 (ADR 0057), v1.0 acceptance criterion 4: a guide keeps versions (before its first change, after ten quiet
/// minutes of editing, by name, and around a restore); versions are compared word by word and row by row, with the
/// screenshots that changed; restoring one works and makes a new version; versions share images rather than copying
/// them. PRV-07: blurs flattened since a version stay flattened, in the version and after restoring it.
/// </summary>
public sealed class GuideVersionTests(VersionFixture app) : IClassFixture<VersionFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(VersionFixture.Ed);

    private DateTime Now => app.Clock.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task A_guide_keeps_how_it_was_before_its_first_change_and_a_version_once_editing_has_been_quiet()
    {
        var guide = await app.Factory.CreateGuideAsync(VersionFixture.Ed, "Quiet editing");
        (await VersionsAsync(Ed, guide.Id)).Should().BeEmpty("a guide made before versions existed has none until it changes");

        // The first change keeps the guide as it was first: version 1, with the text as it was.
        await EditAsync(Ed, guide.Id, guide.TextStepId, "<p>Wait for the upload.</p>");
        var versions = await VersionsAsync(Ed, guide.Id);
        versions.Should().ContainSingle();
        (versions[0].GetProperty("number").GetInt32(), versions[0].GetProperty("kind").GetString(), versions[0].GetProperty("stepCount").GetInt32())
            .Should().Be((1, "Automatic", 2));
        var first = await DiffAsync(Ed, guide.Id, 1);
        Text(first.GetProperty("rows")[1].GetProperty("text")).Should().Be("Wait for the [-receipt to ]upload.");

        // Every change pushes the next version back: it is made once nobody has changed the guide for ten minutes.
        await app.Factory.RunJobsAsync();
        app.Clock.Advance(TimeSpan.FromMinutes(6));
        await EditAsync(Ed, guide.Id, guide.TextStepId, "<p>Wait for the upload to finish.</p>");
        await app.Factory.RunJobsAsync();
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        await app.Factory.RunJobsAsync();
        (await VersionsAsync(Ed, guide.Id)).Should().ContainSingle("the editing has not been quiet for ten minutes yet");

        app.Clock.Advance(TimeSpan.FromMinutes(6));
        await app.Factory.RunJobsAsync();
        versions = await VersionsAsync(Ed, guide.Id);
        versions.Select(v => v.GetProperty("number").GetInt32()).Should().Equal(2, 1);
        versions[0].GetProperty("kind").GetString().Should().Be("Automatic");
        versions[0].GetProperty("authorId").GetGuid().Should().Be(await app.Factory.UserIdAsync(VersionFixture.Ed), "an automatic version is by whoever changed the guide last");
        Text((await DiffAsync(Ed, guide.Id, 1, 2)).GetProperty("rows")[1].GetProperty("text")).Should().Be("Wait for the [-receipt][+upload] to [-upload][+finish].");
        (await DiffAsync(Ed, guide.Id, 2)).GetProperty("changed").GetBoolean().Should().BeFalse("version 2 is the guide as it is now");

        // Quiet with nothing new: no more versions, and nothing left waiting.
        app.Clock.Advance(TimeSpan.FromMinutes(30));
        await app.Factory.RunJobsAsync();
        (await VersionsAsync(Ed, guide.Id)).Should().HaveCount(2);
        (await GuideData.QueryAsync(app.Factory, db => db.GuideSnapshotSchedules.AnyAsync(s => s.GuideId == guide.Id, Token))).Should().BeFalse();

        // A title change counts as a change too.
        var current = await GuideAsync(Ed, guide.Id);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion = current.GetProperty("rowVersion").GetString(), title = "Quiet editing, revised" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await app.Factory.RunJobsAsync();
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await app.Factory.RunJobsAsync();
        var titled = await VersionsAsync(Ed, guide.Id);
        titled.Select(v => v.GetProperty("number").GetInt32()).Should().Equal(3, 2, 1);
        Text((await DiffAsync(Ed, guide.Id, 2, 3)).GetProperty("title")).Should().Be("Quiet editing[+, revised]");
    }

    [Fact]
    public async Task People_who_can_edit_save_and_name_versions_and_nobody_else_sees_them()
    {
        var guide = await app.Factory.CreateGuideAsync(VersionFixture.Ed, "Named versions");
        await app.Factory.ShareAsync(guide.Id, VersionFixture.Eve, SharePermission.Edit);
        await app.Factory.ShareAsync(guide.Id, VersionFixture.Vic, SharePermission.View);
        var url = $"/api/v1/guides/{guide.Id}/versions";
        var eve = app.Browser(VersionFixture.Eve);

        var saved = await eve.SendJsonAsync(HttpMethod.Post, url, new { name = "  Before the\n audit  " });
        saved.StatusCode.Should().Be(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync(Token));
        saved.Headers.Location!.OriginalString.Should().Be($"{url}/1");
        var version = await saved.Content.ReadFromJsonAsync<JsonElement>(Token);
        (version.GetProperty("number").GetInt32(), version.GetProperty("kind").GetString(), version.GetProperty("name").GetString(), version.GetProperty("title").GetString())
            .Should().Be((1, "Named", "Before the audit", "Named versions"), "a name is one line, trimmed");
        version.GetProperty("authorId").GetGuid().Should().Be(await app.Factory.UserIdAsync(VersionFixture.Eve));

        // A long name is cut, a far too long one refused.
        (await eve.SendJsonAsync(HttpMethod.Post, url, new { name = new string('a', 401) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var long_ = await (await eve.SendJsonAsync(HttpMethod.Post, url, new { name = new string('b', 300) })).Content.ReadFromJsonAsync<JsonElement>(Token);
        long_.GetProperty("name").GetString().Should().HaveLength(GuideVersion.NameMaxLength);

        // A version is renamed; an automatic one that gets a name is kept for good.
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/1", new { name = "Audited" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/99", new { name = "Nothing" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/1", new { name = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await EditAsync(Ed, guide.Id, guide.TextStepId, "<p>Changed after the audit.</p>");
        await app.Factory.RunJobsAsync();
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await app.Factory.RunJobsAsync();
        var automatic = (await VersionsAsync(Ed, guide.Id))[0];
        (automatic.GetProperty("number").GetInt32(), automatic.GetProperty("kind").GetString()).Should().Be((3, "Automatic"));
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/3", new { name = "After the audit" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await VersionsAsync(Ed, guide.Id)).Select(v => (v.GetProperty("name").GetString(), v.GetProperty("kind").GetString()))
            .Should().Equal(("After the audit", "Named"), (new string('b', 200), "Named"), ("Audited", "Named"));

        // Viewers and people without access see none of it.
        var vic = app.Browser(VersionFixture.Vic);
        (await vic.SendJsonAsync(HttpMethod.Get, url, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.SendJsonAsync(HttpMethod.Post, url, new { name = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.SendJsonAsync(HttpMethod.Get, $"{url}/1/diff", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.SendJsonAsync(HttpMethod.Post, $"{url}/1/restore")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.GetAsync($"/guides/{guide.Id}/versions/1/rows/{guide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var olive = app.Browser(VersionFixture.Olive);
        (await olive.SendJsonAsync(HttpMethod.Get, url, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.OK, "the workspace's Owner manages every guide");
        (await VersionsAsync(Ed, guide.Id)).Should().HaveCount(3, "nothing the viewer tried was saved");

        // EDT-12: the name is optional; a version saved without one is a named version all the same (kept for good).
        var unnamed = await eve.SendJsonAsync(HttpMethod.Post, url, new { name = " " });
        unnamed.StatusCode.Should().Be(HttpStatusCode.Created);
        var plain = await unnamed.Content.ReadFromJsonAsync<JsonElement>(Token);
        (plain.GetProperty("number").GetInt32(), plain.GetProperty("kind").GetString(), plain.GetProperty("name").ValueKind).Should().Be((4, "Named", JsonValueKind.Null));
        (await eve.SendJsonAsync(HttpMethod.Post, url, new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.CountAsync(m => m.Type == "guide.version_saved" && m.PayloadJson.Contains(guide.Id.ToString()), Token))).Should().Be(4);
    }

    [Fact]
    public async Task Comparing_shows_text_word_by_word_and_what_happened_to_each_row_and_screenshot()
    {
        var guide = await app.Factory.CreateGuideAsync(VersionFixture.Ed, "Expense report", uniqueImage: true);
        await app.Factory.SetViewAsync(guide.ImageStepId, new StepView { Highlight = GuideData.SeededView.Highlight });
        (await SaveAsync(Ed, guide.Id, "First")).Should().Be(1);

        // The text and the highlight of step 1 change, a callout comes after it, step 2 goes, and the title changes.
        await EditAsync(Ed, guide.Id, guide.ImageStepId, "<p>Click <strong>New report</strong></p>");
        await LayersAsync(Ed, guide.Id, guide.ImageStepId, new { highlight = new { x = 10, y = 300, width = 120, height = 40 } });
        var callout = await AddAsync(Ed, guide.Id, guide.ImageStepId, new { kind = "Callout", calloutStyle = "Warning", instructionHtml = "<p>Keep the receipt.</p>" });
        await DeleteAsync(Ed, guide.Id, guide.TextStepId);
        var current = await GuideAsync(Ed, guide.Id);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion = current.GetProperty("rowVersion").GetString(), title = "Expense claim" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await SaveAsync(Ed, guide.Id, "Second")).Should().Be(2);

        var diff = await DiffAsync(Ed, guide.Id, 1, 2);
        diff.GetProperty("changed").GetBoolean().Should().BeTrue();
        Text(diff.GetProperty("title")).Should().Be("Expense [-report][+claim]");
        var rows = diff.GetProperty("rows").EnumerateArray().ToList();
        rows.Select(r => (r.GetProperty("id").GetGuid(), r.GetProperty("change").GetString())).Should().Equal(
            (guide.ImageStepId, "Changed"),
            (guide.TextStepId, "Removed"),
            (callout, "Added"));

        var step = rows[0];
        Text(step.GetProperty("text")).Should().Be("Click New [-expense][+report]");
        (step.GetProperty("imageChanged").GetBoolean(), step.GetProperty("layersChanged").GetBoolean()).Should().Be((false, true), "the same screenshot with another highlight");
        (step.GetProperty("beforeNumber").GetInt32(), step.GetProperty("afterNumber").GetInt32()).Should().Be((1, 1));
        step.GetProperty("beforeImage").GetString().Should().Be($"/guides/{guide.Id}/versions/1/rows/{guide.ImageStepId}/image?w=800");
        step.GetProperty("afterImage").GetString().Should().Be($"/guides/{guide.Id}/versions/2/rows/{guide.ImageStepId}/image?w=800");
        (rows[1].GetProperty("beforeNumber").GetInt32(), Text(rows[1].GetProperty("text"))).Should().Be((2, "[-Wait for the receipt to upload.]"));
        rows[1].GetProperty("beforeImage").ValueKind.Should().Be(JsonValueKind.Null, "it had no screenshot");
        (rows[2].GetProperty("kind").GetString(), rows[2].GetProperty("afterStyle").GetString(), Text(rows[2].GetProperty("text"))).Should().Be(("Callout", "Warning", "[+Keep the receipt.]"));
        rows[2].GetProperty("afterNumber").ValueKind.Should().Be(JsonValueKind.Null, "callouts are not numbered");

        // The screenshots as each version showed them: renditions, with the layers of the time drawn in.
        var before = await Ed.GetAsync(step.GetProperty("beforeImage").GetString()!);
        before.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var after = await Ed.GetAsync(step.GetProperty("afterImage").GetString()!);
        TestBrowser.Location(after).Should().NotBe(TestBrowser.Location(before));
        var image = await Ed.GetAsync(TestBrowser.Location(before));
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        image.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        (await Ed.GetAsync($"/guides/{guide.Id}/versions/1/rows/{callout}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound, "version 1 did not have the callout");
        (await Ed.GetAsync($"/guides/{guide.Id}/versions/9/rows/{guide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Compared with the guide as it is now: links to the current screenshot; no comparison with a version that does not exist.
        (await DiffAsync(Ed, guide.Id, 2)).GetProperty("changed").GetBoolean().Should().BeFalse();
        var now = await DiffAsync(Ed, guide.Id, 1);
        now.GetProperty("with").ValueKind.Should().Be(JsonValueKind.Null);
        now.GetProperty("rows")[0].GetProperty("afterImage").GetString().Should().Be($"/guides/{guide.Id}/steps/{guide.ImageStepId}/image?w=800");
        (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}/versions/1/diff?with=7", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}/versions/7/diff", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Restoring_a_version_brings_back_its_rows_and_screenshots_without_copying_them_and_makes_a_new_version()
    {
        var guide = await app.Factory.CreateGuideAsync(VersionFixture.Ed, "Restored", uniqueImage: true);
        await app.Factory.SetViewAsync(guide.ImageStepId, new StepView { Highlight = GuideData.SeededView.Highlight });
        var original = await GuideAsync(Ed, guide.Id);
        (await SaveAsync(Ed, guide.Id, "As recorded")).Should().Be(1);

        // Then: new text, a new screenshot, a new step, and the second step deleted.
        await EditAsync(Ed, guide.Id, guide.ImageStepId, "<p>Click <strong>New claim</strong></p>");
        await ReplaceImageAsync(Ed, guide.Id, guide.ImageStepId);
        var added = await AddAsync(Ed, guide.Id, guide.TextStepId, new { instructionHtml = "<p>Submit it.</p>" });
        await DeleteAsync(Ed, guide.Id, guide.TextStepId);
        var replaced = (await StoredAsync(guide.ImageStepId)).ImageBlobKey!;

        // No step shows the first screenshot now, but version 1 does, so the storage clean-up keeps it.
        await app.Factory.SweepImagesAsync(Now);
        await app.Factory.SweepImagesAsync(Now.AddDays(2));
        (await BlobExistsAsync(guide.ImageKey)).Should().BeTrue("version 1 still shows it");
        var files = await GuideData.QueryAsync(app.Factory, db => db.Blobs.CountAsync(Token));

        var restored = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/versions/1/restore");
        restored.StatusCode.Should().Be(HttpStatusCode.OK, await restored.Content.ReadAsStringAsync(Token));
        var answer = await restored.Content.ReadFromJsonAsync<JsonElement>(Token);
        (answer.GetProperty("number").GetInt32(), answer.GetProperty("beforeNumber").GetInt32(), answer.GetProperty("restoredNumber").GetInt32(), answer.GetProperty("keptImages").GetInt32())
            .Should().Be((1, 2, 3, 0));

        // The guide is as version 1 was: the same rows (the deleted one back) with their text and screenshot; the
        // screenshot is the same file, not a copy, and the step added since is deleted (it can be restored for an hour).
        var now = await GuideAsync(Ed, guide.Id);
        Rows(now).Should().Equal(Rows(original));
        var step = await StoredAsync(guide.ImageStepId);
        (step.ImageBlobKey, step.ViewJson).Should().Be((guide.ImageKey, new StepView { Highlight = GuideData.SeededView.Highlight }.ToJson()));
        (await GuideData.QueryAsync(app.Factory, db => db.Blobs.CountAsync(Token))).Should().Be(files, "versions share images: a restore stores no file");
        (await StoredAsync(added)).DeletedUtc.Should().NotBeNull();
        var images = await GuideData.QueryAsync(app.Factory, db => db.GuideVersionImages.Where(i => i.GuideId == guide.Id).Select(i => i.BlobKey).Distinct().ToListAsync(Token));
        images.Should().BeEquivalentTo([guide.ImageKey, replaced], "every version points at the stored screenshots");

        // The restore made two versions: the guide as it was before (so the restore can be undone), and the guide as
        // the restore made it, equal to version 1. It is audited.
        (await VersionsAsync(Ed, guide.Id)).Select(v => (v.GetProperty("number").GetInt32(), v.GetProperty("kind").GetString(), v.GetProperty("restoredNumber").ValueKind == JsonValueKind.Null ? 0 : v.GetProperty("restoredNumber").GetInt32()))
            .Should().Equal((3, "Restored", 1), (2, "BeforeRestore", 1), (1, "Named", 0));
        (await DiffAsync(Ed, guide.Id, 1, 3)).GetProperty("changed").GetBoolean().Should().BeFalse();
        await app.Factory.RunJobsAsync();
        (await app.Factory.EventsAsync("guide.version_restored")).Should().ContainSingle(e => e.Contains(guide.Id.ToString()));

        // Restoring version 2 undoes the restore.
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/versions/2/restore")).StatusCode.Should().Be(HttpStatusCode.OK);
        Rows(await GuideAsync(Ed, guide.Id)).Select(r => r.Id).Should().Equal(guide.ImageStepId, added);
        (await StoredAsync(guide.ImageStepId)).ImageBlobKey.Should().Be(replaced);
        (await VersionsAsync(Ed, guide.Id)).Select(v => v.GetProperty("kind").GetString())
            .Should().Equal(new[] { "Restored", "Restored", "BeforeRestore", "Named" }, "version 3 already had the guide as it was before this restore");

        // A row deleted for good since comes back with its id.
        app.Clock.Advance(StepService.UndoWindow + TimeSpan.FromMinutes(1));
        await app.Factory.RunJobsAsync();
        (await GuideData.QueryAsync(app.Factory, db => db.Steps.IgnoreQueryFilters().AnyAsync(s => s.Id == guide.TextStepId, Token))).Should().BeFalse("it was purged");
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/versions/1/restore")).StatusCode.Should().Be(HttpStatusCode.OK);
        Rows(await GuideAsync(Ed, guide.Id)).Should().Equal(Rows(original));

        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/versions/42/restore")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Blurs_flattened_since_a_version_stay_flattened_in_it_and_after_restoring_it()
    {
        await SetPolicyAsync(OriginalsPolicy.KeepNone);
        try
        {
            var guide = await app.Factory.CreateGuideAsync(VersionFixture.Ed, "Blurred later", uniqueImage: true);
            await app.Factory.SetViewAsync(guide.ImageStepId, new StepView { Highlight = GuideData.SeededView.Highlight });
            (await SaveAsync(Ed, guide.Id, "Before the blur")).Should().Be(1);

            // Version 1 shows the secret, as the guide did then.
            var address = $"/guides/{guide.Id}/versions/1/rows/{guide.ImageStepId}/image";
            var signed = TestBrowser.Location(await Ed.GetAsync(address));
            GuideData.SecretDetail(await (await Ed.GetAsync(signed)).Content.ReadAsByteArrayAsync(Token)).Should().BeGreaterThan(200);

            // Then the secret is blurred and the review finished: it is drawn into the screenshot, and no original is kept.
            await LayersAsync(Ed, guide.Id, guide.ImageStepId, new
            {
                highlight = new { x = 250, y = 200, width = 80, height = 30 },
                blurs = new[] { new { x = GuideData.Secret.X, y = GuideData.Secret.Y, width = GuideData.Secret.Width, height = GuideData.Secret.Height } },
            });
            (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/redactions/finish")).StatusCode.Should().Be(HttpStatusCode.Accepted);
            await app.Factory.RunJobsAsync();
            var flattened = await StoredAsync(guide.ImageStepId);
            flattened.ImageBlobKey.Should().NotBe(guide.ImageKey);
            flattened.OriginalBlobKey.Should().BeNull();

            // Version 1 no longer shows that screenshot, not even at an address handed out before, nor keeps its file.
            (await Ed.GetAsync(address)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Ed.GetAsync(signed)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            await app.Factory.SweepImagesAsync(Now);
            await app.Factory.SweepImagesAsync(Now.AddDays(2));
            (await BlobExistsAsync(guide.ImageKey)).Should().BeFalse("the workspace keeps no originals, and versions keep none either");

            // Restoring version 1 brings its text back, but the step keeps its flattened screenshot.
            await EditAsync(Ed, guide.Id, guide.ImageStepId, "<p>Something else</p>");
            var restored = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/versions/1/restore");
            (await restored.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("keptImages").GetInt32().Should().Be(1);
            var step = await StoredAsync(guide.ImageStepId);
            (step.InstructionText, step.ImageBlobKey).Should().Be(("Click New expense", flattened.ImageBlobKey));
        }
        finally
        {
            await SetPolicyAsync(OriginalsPolicy.KeepForAdmins);
        }
    }

    [Fact]
    public async Task A_restored_screenshot_with_blurs_no_longer_in_review_is_flattened_at_once()
    {
        // The seeded screenshot has its secret blurred as a layer, and no review running (made before reviews ended by
        // themselves); version 1 shows it so. Then the step gets another screenshot.
        var guide = await app.Factory.CreateGuideAsync(VersionFixture.Ed, "Blurred then", uniqueImage: true);
        (await SaveAsync(Ed, guide.Id, "Blurred")).Should().Be(1);
        (await GuideData.QueryAsync(app.Factory, db => db.GuideVersionImages.SingleAsync(i => i.GuideId == guide.Id, Token))).KeepsBlob
            .Should().BeFalse("a version does not keep alive a screenshot whose blurs are not drawn in");
        await ReplaceImageAsync(Ed, guide.Id, guide.ImageStepId);

        // Restoring version 1 brings the screenshot back with its blur drawn in, keeping the original for Admins.
        var restored = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/versions/1/restore");
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        var step = await StoredAsync(guide.ImageStepId);
        step.OriginalBlobKey.Should().Be(guide.ImageKey);
        step.ImageBlobKey.Should().NotBe(guide.ImageKey);
        (step.ImageFlattenedUtc, step.FlattenDueUtc).Should().Be((Now, (DateTime?)null));
        var view = StepView.Parse(step.ViewJson);
        (view.Blurs.Count, view.Highlight).Should().Be((0, GuideData.SeededView.Highlight));
        GuideData.SecretDetail(await ReadBlobAsync(step.ImageBlobKey!)).Should().BeLessThan(10);

        // The version the restore made shows the flattened screenshot.
        var made = (await restored.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("restoredNumber").GetInt32();
        var shown = TestBrowser.Location(await Ed.GetAsync($"/guides/{guide.Id}/versions/{made}/rows/{guide.ImageStepId}/image"));
        GuideData.SecretDetail(await (await Ed.GetAsync(shown)).Content.ReadAsByteArrayAsync(Token)).Should().BeLessThan(10);
    }

    [Fact]
    public async Task Automatic_versions_are_thinned_out_as_they_age_and_the_others_are_kept()
    {
        var guide = await app.Factory.CreateTextGuideAsync(VersionFixture.Ed, "Thinned", steps: ["One"]);
        var lonely = await app.Factory.CreateTextGuideAsync(VersionFixture.Ed, "One old version", steps: ["Two"]);
        var day = Now.Date;
        var (data, hash) = GuideSnapshots.Write(new GuideSnapshot("Thinned", string.Empty, []));
        GuideVersion Version(Guid guideId, int number, GuideVersionKind kind, DateTime created) => new()
        {
            GuideId = guideId, Number = number, Kind = kind, CreatedUtc = created, Title = "Thinned", Snapshot = data, ContentHash = hash,
        };
        await GuideData.ExecuteAsync(app.Factory, db =>
        {
            db.GuideVersions.AddRange(
                Version(guide, 1, GuideVersionKind.Automatic, day.AddDays(-400).AddHours(12)),
                Version(guide, 2, GuideVersionKind.Named, day.AddDays(-400).AddHours(12.1)),
                Version(guide, 3, GuideVersionKind.Automatic, day.AddDays(-200).AddHours(12)),
                Version(guide, 4, GuideVersionKind.Automatic, day.AddDays(-200).AddHours(12.1)),
                Version(guide, 5, GuideVersionKind.Automatic, day.AddDays(-20).AddHours(12)),
                Version(guide, 6, GuideVersionKind.Automatic, day.AddDays(-20).AddHours(12.1)),
                Version(guide, 7, GuideVersionKind.BeforeRestore, day.AddDays(-20).AddHours(12.2)),
                Version(guide, 8, GuideVersionKind.Automatic, Now.AddHours(-3)),
                Version(guide, 9, GuideVersionKind.Automatic, Now.AddHours(-2)),
                Version(lonely, 1, GuideVersionKind.Automatic, day.AddDays(-500)));
            return Task.CompletedTask;
        });

        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<VersionRetentionTask>().Single().RunAsync(Token);
        }

        // Older than a year: gone. Within the year, the last of each week; within 30 days, the last of each day; the
        // last day, all. Named and restore versions stay, and so does each guide's newest.
        (await NumbersAsync(guide)).Should().Equal(2, 4, 6, 7, 8, 9);
        (await NumbersAsync(lonely)).Should().Equal(1);
    }

    [Fact]
    public async Task EDT12_publishing_a_guide_keeps_a_version_of_it_as_published_with_its_blurs_drawn_in()
    {
        var guide = await app.Factory.CreateGuideAsync(VersionFixture.Ed, "Publishing");
        var current = await GuideAsync(Ed, guide.Id);
        current.GetProperty("status").GetString().Should().Be("Draft");
        var published = await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion = current.GetProperty("rowVersion").GetString(), status = "Published" });
        published.StatusCode.Should().Be(HttpStatusCode.OK, await published.Content.ReadAsStringAsync(Token));

        // Before the first change, the guide as it was; then the guide as it was published, by whoever published it.
        var versions = await VersionsAsync(Ed, guide.Id);
        versions.Select(v => (v.GetProperty("number").GetInt32(), v.GetProperty("kind").GetString())).Should().Equal((2, "Published"), (1, "Automatic"));
        versions[0].GetProperty("authorId").GetGuid().Should().Be(await app.Factory.UserIdAsync(VersionFixture.Ed));

        // Its screenshot has what was blurred drawn in, as a file of its own: no review or originals policy changes it.
        GuideSnapshot? snapshot;
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            snapshot = await scope.ServiceProvider.GetRequiredService<VersionService>().ReadAsync(guide.Id, 2, Token);
        }

        var image = snapshot!.Rows.Single(r => r.Id == guide.ImageStepId).Image!;
        image.Key.Should().NotBe(guide.ImageKey);
        StepView.Parse(image.ViewJson).BlurredRegions.Should().BeEmpty();
        (await GuideData.QueryAsync(app.Factory, db => db.Guides.Where(g => g.Id == guide.Id).Select(g => g.PublishedVersionNumber).SingleAsync(Token)))
            .Should().BeNull("without approvals, readers read the guide as it is");

        // Saving it as published again keeps nothing new; publishing it again after a draft keeps another.
        async Task StatusAsync(string status)
        {
            var guideNow = await GuideAsync(Ed, guide.Id);
            var response = await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion = guideNow.GetProperty("rowVersion").GetString(), status });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await StatusAsync("Published");
        (await VersionsAsync(Ed, guide.Id)).Should().HaveCount(2);
        await StatusAsync("Draft");
        await EditAsync(Ed, guide.Id, guide.TextStepId, "<p>Wait for the receipt to arrive.</p>");
        await StatusAsync("Published");
        (await VersionsAsync(Ed, guide.Id)).Select(v => v.GetProperty("kind").GetString()).Should().Equal("Published", "Published", "Automatic");
        Text((await DiffAsync(Ed, guide.Id, 2, 3)).GetProperty("rows")[1].GetProperty("text")).Should().Be("Wait for the receipt to [-upload][+arrive].");
    }

    private Task<List<int>> NumbersAsync(Guid guideId) =>
        GuideData.QueryAsync(app.Factory, db => db.GuideVersions.Where(v => v.GuideId == guideId).OrderBy(v => v.Number).Select(v => v.Number).ToListAsync(Token));

    /// <summary>A text compared word by word, written as <c>kept [-removed][+added]</c>.</summary>
    private static string Text(JsonElement spans) => string.Concat(spans.EnumerateArray().Select(s =>
    {
        var text = s.GetProperty("text").GetString();
        return s.GetProperty("kind").GetString() switch
        {
            "Added" => $"[+{text}]",
            "Removed" => $"[-{text}]",
            _ => text,
        };
    }));

    private static async Task<JsonElement> GuideAsync(TestBrowser browser, Guid guideId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static List<(Guid Id, string Html)> Rows(JsonElement guide) =>
        [.. guide.GetProperty("steps").EnumerateArray().Select(s => (s.GetProperty("id").GetGuid(), s.GetProperty("instructionHtml").GetString()!))];

    private static async Task<string> RowVersionAsync(TestBrowser browser, Guid guideId, Guid stepId) =>
        (await GuideAsync(browser, guideId)).GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == stepId).GetProperty("rowVersion").GetString()!;

    private static async Task EditAsync(TestBrowser browser, Guid guideId, Guid stepId, string html)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guideId}/steps/{stepId}", new { rowVersion = await RowVersionAsync(browser, guideId, stepId), instructionHtml = html });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
    }

    private static async Task LayersAsync(TestBrowser browser, Guid guideId, Guid stepId, object view)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guideId}/steps/{stepId}", new { rowVersion = await RowVersionAsync(browser, guideId, stepId), view });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
    }

    private static async Task<Guid> AddAsync(TestBrowser browser, Guid guideId, Guid afterStepId, object fields)
    {
        var body = JsonSerializer.SerializeToNode(fields)!.AsObject();
        body["afterStepId"] = afterStepId;
        var response = await browser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/steps", body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("step").GetProperty("id").GetGuid();
    }

    private static async Task DeleteAsync(TestBrowser browser, Guid guideId, Guid stepId)
    {
        var rowVersion = Uri.EscapeDataString(await RowVersionAsync(browser, guideId, stepId));
        (await browser.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guideId}/steps/{stepId}?rowVersion={rowVersion}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task ReplaceImageAsync(TestBrowser browser, Guid guideId, Guid stepId)
    {
        using var form = new MultipartFormDataContent();
        var image = new ByteArrayContent(GuideData.Screenshot(unique: true));
        image.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        form.Add(image, "image", "screenshot.png");
        form.Add(new StringContent(await RowVersionAsync(browser, guideId, stepId)), "rowVersion");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/guides/{guideId}/steps/{stepId}/image") { Content = form };
        request.Headers.Add("RequestVerificationToken", await browser.AntiforgeryTokenAsync());
        var response = await browser.Client.SendAsync(request, Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
    }

    private static async Task<List<JsonElement>> VersionsAsync(TestBrowser browser, Guid guideId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}/versions", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).EnumerateArray()];
    }

    private static async Task<int> SaveAsync(TestBrowser browser, Guid guideId, string name)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/versions", new { name });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("number").GetInt32();
    }

    private static async Task<JsonElement> DiffAsync(TestBrowser browser, Guid guideId, int number, int? with = null)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}/versions/{number}/diff{(with is { } w ? $"?with={w}" : string.Empty)}", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private Task<Step> StoredAsync(Guid stepId) =>
        GuideData.QueryAsync(app.Factory, db => db.Steps.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == stepId, Token));

    private Task SetPolicyAsync(OriginalsPolicy policy) =>
        GuideData.ExecuteAsync(app.Factory, db => db.Workspaces.Where(w => w.Name == VersionFixture.Workspace).ExecuteUpdateAsync(set => set.SetProperty(w => w.OriginalsPolicy, policy), Token));

    private Task<bool> BlobExistsAsync(string key) => app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(key, Token);

    private async Task<byte[]> ReadBlobAsync(string key)
    {
        await using var stream = await app.Factory.Services.GetRequiredService<IBlobStore>().OpenReadAsync(key, Token);
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy, Token);
        return copy.ToArray();
    }
}
