using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// Class fixture for <see cref="PageVersionTests"/> and <see cref="PageReviewTests"/>: workspace "Page versions" with
/// Olive (Owner), Ed and Eve (Editors) and Vic (Viewer), a shared folder everyone can read, and a clock the tests move on.
/// </summary>
public sealed class PageVersionFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Workspace = "Page versions";
    public const string Olive = "olive@pageversions.example";
    public const string Ed = "ed@pageversions.example";
    public const string Eve = "eve@pageversions.example";
    public const string Vic = "vic@pageversions.example";

    private readonly Dictionary<string, TestBrowser> _browsers = [];

    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public Guid WorkspaceId { get; private set; }

    public Guid OliveId { get; private set; }

    public Folder Handbook { get; private set; } = null!;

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
        WorkspaceId = await Factory.WorkspaceIdAsync(Workspace);
        OliveId = await Factory.UserIdAsync(Olive);
        Handbook = await Factory.CreateFolderAsync(WorkspaceId, OliveId, "Handbook");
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
/// EDT-12 and COL-04 for pages (ADR 0074, as ADR 0057 and 0058 for guides): a page has a status; it keeps versions
/// (after ten quiet minutes of editing, by name, when published, and around a restore) that share its stored files;
/// people who can edit it list and restore them; in a folder that requires approvals, readers get the published
/// version while editors change the page, and nothing while none is published.
/// </summary>
public sealed class PageVersionTests(PageVersionFixture app) : IClassFixture<PageVersionFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ed => app.Browser(PageVersionFixture.Ed);

    private TestBrowser Vic => app.Browser(PageVersionFixture.Vic);

    private TestBrowser Olive => app.Browser(PageVersionFixture.Olive);

    private TestBrowser Eve => app.Browser(PageVersionFixture.Eve);

    [Fact]
    public async Task A_page_keeps_a_version_once_editing_has_been_quiet_and_when_saved_by_name_EDT_12()
    {
        var id = (await Ed.CreatePageAsync("Quiet editing", app.Handbook.Id)).Id();
        var text = await Ed.AddBlockAsync(id, "Text", new { html = "<p>Bring your laptop.</p>" });
        (await VersionsAsync(Ed, id)).Should().BeEmpty("an empty page is not worth a version");

        // A version is made once nobody has changed the page for ten minutes, by whoever changed it last.
        await app.Factory.RunJobsAsync();
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        await app.Factory.RunJobsAsync();
        (await VersionsAsync(Ed, id)).Should().BeEmpty("the editing has not been quiet for ten minutes yet");
        app.Clock.Advance(TimeSpan.FromMinutes(6));
        await app.Factory.RunJobsAsync();
        var versions = await VersionsAsync(Ed, id);
        versions.Should().ContainSingle();
        (versions[0].GetProperty("number").GetInt32(), versions[0].GetProperty("kind").GetString(), versions[0].GetProperty("stepCount").GetInt32(), versions[0].GetProperty("authorId").GetGuid())
            .Should().Be((1, "Automatic", 1, await app.Factory.UserIdAsync(PageVersionFixture.Ed)));
        (await GuideData.QueryAsync(app.Factory, db => db.PageSnapshotSchedules.AnyAsync(s => s.PageId == id, Ct))).Should().BeFalse("nothing is left waiting");

        // Nothing new: no more versions. A change: the next version, with the block as it is now.
        app.Clock.Advance(TimeSpan.FromMinutes(30));
        await app.Factory.RunJobsAsync();
        (await VersionsAsync(Ed, id)).Should().ContainSingle();
        await Ed.UpdatedBlockAsync(id, text, new { html = "<p>Bring your laptop and your badge.</p>" });
        await app.Factory.RunJobsAsync();
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await app.Factory.RunJobsAsync();
        (await VersionsAsync(Ed, id)).Select(v => v.GetProperty("number").GetInt32()).Should().Equal(2, 1);
        (await VersionAsync(Ed, id, 1)).GetProperty("blocks")[0].GetProperty("html").GetString().Should().Be("<p>Bring your laptop.</p>");
        (await VersionAsync(Ed, id, 2)).GetProperty("blocks")[0].GetProperty("html").GetString().Should().Be("<p>Bring your laptop and your badge.</p>");

        // A version saved by name is one line, trimmed; it can be renamed.
        var saved = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions", new { name = "  Before the\n audit  " });
        saved.StatusCode.Should().Be(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync(Ct));
        saved.Headers.Location!.OriginalString.Should().Be($"/api/v1/pages/{id}/versions/3");
        var named = await saved.Content.ReadFromJsonAsync<JsonElement>(Ct);
        (named.GetProperty("number").GetInt32(), named.GetProperty("kind").GetString(), named.GetProperty("name").GetString(), named.GetProperty("title").GetString())
            .Should().Be((3, "Named", "Before the audit", "Quiet editing"));

        // EDT-12: the name is optional when saving; naming a version still needs one.
        var unnamed = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions", new { name = " " }), HttpStatusCode.Created);
        (unnamed.GetProperty("number").GetInt32(), unnamed.GetProperty("kind").GetString(), unnamed.GetProperty("name").ValueKind).Should().Be((4, "Named", JsonValueKind.Null));
        (await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions", new { }), HttpStatusCode.Created)).GetProperty("number").GetInt32().Should().Be(5);
        (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.CountAsync(m => m.Type == "page.version_saved" && m.PayloadJson.Contains(id.ToString()), Ct))).Should().Be(3);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}/versions/4", new { name = " " }).RefusedAsync()).Should().Contain("Name the version.");
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}/versions/1", new { name = "First draft" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var renamed = (await VersionsAsync(Ed, id)).Single(v => v.GetProperty("number").GetInt32() == 1);
        (renamed.GetProperty("kind").GetString(), renamed.GetProperty("name").GetString()).Should().Be(("Named", "First draft"), "a named version is no longer removed by the retention rules");
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}/versions/99", new { name = "Nothing" })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Readers do not see the history, nor change it.
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}/versions", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Vic.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions", new { name = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Vic.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions/1/restore", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // The editor offers the history, in the guides' panel; the viewer does not.
        var panel = (await Ed.OpenAsync($"/pages/{id}/edit")).QuerySelector("#history-panel")!;
        (panel.GetAttribute("data-url"), panel.GetAttribute("data-item-type")).Should().Be(($"/api/v1/pages/{id}/versions", "Page"));
        (await Vic.OpenAsync($"/pages/{id}")).QuerySelector("#history-panel").Should().BeNull();
    }

    [Fact]
    public async Task Restoring_a_version_keeps_the_page_as_it_was_and_brings_back_its_title_and_blocks_EDT_12()
    {
        var id = (await Ed.CreatePageAsync("Restore me", app.Handbook.Id)).Id();
        var heading = await Ed.AddBlockAsync(id, "Heading", new { text = "Start" });
        var text = await Ed.AddBlockAsync(id, "Text", new { html = "<p>One</p>" });
        var good = (await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions", new { name = "Good" }), HttpStatusCode.Created)).GetProperty("number").GetInt32();

        // The page changes: a new title, the heading reworded, the text removed and another block added.
        var page = await Ed.GetPageAsync(id);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = page.GetProperty("rowVersion").GetString(), title = "Restore me, changed" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await Ed.UpdatedBlockAsync(id, heading, new { text = "Begin" });
        text = (await Ed.GetPageAsync(id)).GetProperty("blocks").EnumerateArray().Single(b => b.Id() == text.Id());
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}/blocks/{text.Id()}?rowVersion={Uri.EscapeDataString(text.GetProperty("rowVersion").GetString()!)}", null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var added = await Ed.AddBlockAsync(id, "Text", new { html = "<p>Two</p>" });

        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions/99/restore", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var restored = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions/{good}/restore", null));
        var after = restored.GetProperty("number").GetInt32();

        // The page is as it was, with the same blocks: the heading changed back, the text brought back, the new one gone.
        page = await Ed.GetPageAsync(id);
        page.GetProperty("title").GetString().Should().Be("Restore me");
        page.GetProperty("rowVersion").GetString().Should().Be(restored.GetProperty("rowVersion").GetString());
        page.GetProperty("blocks").EnumerateArray().Select(b => (b.Id(), b.GetProperty("text").GetString(), b.GetProperty("html").GetString()))
            .Should().Equal((heading.Id(), "Start", heading.GetProperty("html").GetString()), (text.Id(), text.GetProperty("text").GetString(), "<p>One</p>"));
        page.GetProperty("blocks").EnumerateArray().Should().NotContain(b => b.Id() == added.Id());

        // Before restoring, the page was kept as it was; the restore is a version of its own.
        var versions = await VersionsAsync(Ed, id);
        versions[0].GetProperty("number").GetInt32().Should().Be(after);
        (versions[0].GetProperty("kind").GetString(), versions[0].GetProperty("restoredNumber").GetInt32()).Should().Be(("Restored", good));
        (versions[1].GetProperty("kind").GetString(), versions[1].GetProperty("restoredNumber").GetInt32(), versions[1].GetProperty("title").GetString())
            .Should().Be(("BeforeRestore", good, "Restore me, changed"));
        (await VersionAsync(Ed, id, versions[1].GetProperty("number").GetInt32())).GetProperty("blocks").EnumerateArray().Select(b => b.Id()).Should().Equal(heading.Id(), added.Id());
        (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AnyAsync(m => m.Type == "page.version_restored" && m.PayloadJson.Contains(id.ToString()), Ct))).Should().BeTrue();
    }

    [Fact]
    public async Task A_version_is_compared_block_by_block_with_the_page_now_or_with_another_version_EDT_12()
    {
        var id = (await Ed.CreatePageAsync("Before the visit", app.Handbook.Id)).Id();
        var heading = await Ed.AddBlockAsync(id, "Heading", new { text = "Start here" });
        var text = await Ed.AddBlockAsync(id, "Text", new { html = "<p>Bring your laptop.</p>" });
        var image = await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "Image", new { text = "The floor plan" }), GuideData.Screenshot(unique: true), "plan.png", "image/png");
        var first = (await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions", new { name = "First" }), HttpStatusCode.Created)).GetProperty("number").GetInt32();

        // Nothing changed yet.
        var same = await DiffAsync(Ed, id, first);
        same.GetProperty("changed").GetBoolean().Should().BeFalse();
        same.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("change").GetString()).Should().Equal("Same", "Same", "Same");

        // The heading is reworded, the text gets more words, the image another picture, the title changes and a divider comes.
        await Ed.UpdatedBlockAsync(id, heading, new { text = "Begin here" });
        await Ed.UpdatedBlockAsync(id, text, new { html = "<p>Bring your <strong>laptop</strong> and your badge.</p>" });
        image = (await Ed.GetPageAsync(id)).GetProperty("blocks").EnumerateArray().Single(b => b.Id() == image.Id());
        await Ed.UploadedAsync(id, image, GuideData.Screenshot(unique: true), "plan-2.png", "image/png");
        var page = await Ed.GetPageAsync(id);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = page.GetProperty("rowVersion").GetString(), title = "Before your visit" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var divider = await Ed.AddBlockAsync(id, "Divider");

        var diff = await DiffAsync(Ed, id, first);
        diff.GetProperty("changed").GetBoolean().Should().BeTrue();
        (diff.GetProperty("number").GetInt32(), diff.GetProperty("with").ValueKind, diff.GetProperty("description").GetArrayLength()).Should().Be((first, JsonValueKind.Null, 0));
        Spans(diff.GetProperty("title")).Should().Equal(("Same", "Before "), ("Removed", "the"), ("Added", "your"), ("Same", " visit"));
        var rows = diff.GetProperty("rows").EnumerateArray().ToList();
        rows.Select(r => (r.Id(), r.GetProperty("kind").GetString(), r.GetProperty("change").GetString()))
            .Should().Equal((heading.Id(), "Heading", "Changed"), (text.Id(), "Text", "Changed"), (image.Id(), "Image", "Changed"), (divider.Id(), "Divider", "Added"));
        Spans(rows[0].GetProperty("text")).Should().Equal(("Removed", "Start"), ("Added", "Begin"), ("Same", " here"));
        (Side(rows[1].GetProperty("text"), "Added"), Side(rows[1].GetProperty("text"), "Removed")).Should().Be(("Bring your laptop.", "Bring your laptop and your badge."));
        Spans(rows[1].GetProperty("text")).Should().Contain(s => s.Item1 == "Added" && s.Item2.Contains("your badge", StringComparison.Ordinal));
        rows[1].GetProperty("formattingChanged").GetBoolean().Should().BeFalse("the words changed too");
        (rows[2].GetProperty("fileChanged").GetBoolean(), rows[2].GetProperty("contentChanged").GetBoolean()).Should().Be((true, false));
        rows[2].GetProperty("beforeImage").GetString().Should().Be($"/pages/{id}/versions/{first}/blocks/{image.Id()}/image?w=800");
        rows[2].GetProperty("afterImage").GetString().Should().Be($"/pages/{id}/blocks/{image.Id()}/image?w=800");
        rows[0].GetProperty("beforeImage").ValueKind.Should().Be(JsonValueKind.Null);

        // The image as the version keeps it, for editors only.
        var before = await Ed.GetAsync(rows[2].GetProperty("beforeImage").GetString()!);
        before.StatusCode.Should().Be(HttpStatusCode.OK);
        before.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        // The image on the page now: through a signed /media URL, as every current file of a page (ADR 0080).
        var after = await Ed.GetAsync(rows[2].GetProperty("afterImage").GetString()!);
        after.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await Ed.GetAsync(TestBrowser.Location(after))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Vic.GetAsync(rows[2].GetProperty("beforeImage").GetString()!)).StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await Ed.GetAsync($"/pages/{id}/versions/{first}/blocks/{heading.Id()}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.GetAsync($"/pages/{id}/versions/99/blocks/{image.Id()}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Only the formatting of the text: said so, with the same words on both sides.
        var second = (await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions", new { }), HttpStatusCode.Created)).GetProperty("number").GetInt32();
        text = (await Ed.GetPageAsync(id)).GetProperty("blocks").EnumerateArray().Single(b => b.Id() == text.Id());
        await Ed.UpdatedBlockAsync(id, text, new { html = "<p>Bring your laptop and your badge.</p>" });
        var formatting = (await DiffAsync(Ed, id, second)).GetProperty("rows").EnumerateArray().Single(r => r.Id() == text.Id());
        (formatting.GetProperty("change").GetString(), formatting.GetProperty("formattingChanged").GetBoolean()).Should().Be(("Changed", true));

        // Two versions compared: what the first had against what the second had.
        var between = await DiffAsync(Ed, id, first, second);
        between.GetProperty("with").GetInt32().Should().Be(second);
        between.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("change").GetString()).Should().Equal("Changed", "Changed", "Changed", "Added");
        between.GetProperty("rows")[2].GetProperty("afterImage").GetString().Should().Be($"/pages/{id}/versions/{second}/blocks/{image.Id()}/image?w=800");

        // A version that does not exist, and readers: refused.
        (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}/versions/99/diff", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}/versions/{first}/diff?with=99", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}/versions/{first}/diff", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_version_keeps_the_files_of_its_blocks_and_restoring_it_shows_them_again_EDT_12()
    {
        var id = (await Ed.CreatePageAsync("Floor plan", app.Handbook.Id)).Id();
        var image = await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "Image", new { text = "The floor plan" }), GuideData.Screenshot(unique: true), "plan.png", "image/png");
        var key = await GuideData.QueryAsync(app.Factory, db => db.PageBlocks.Where(b => b.Id == image.Id()).Select(b => b.FileKey!).SingleAsync(Ct));
        var number = (await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions", new { name = "With the plan" }), HttpStatusCode.Created)).GetProperty("number").GetInt32();
        (await GuideData.QueryAsync(app.Factory, db => db.PageVersionFiles.AnyAsync(f => f.PageId == id && f.FileKey == key, Ct))).Should().BeTrue();
        var files = await GuideData.QueryAsync(app.Factory, db => db.Blobs.CountAsync(Ct));

        // The page lets go of the image; the clean-up keeps it for the version.
        image = (await Ed.GetPageAsync(id)).GetProperty("blocks")[0];
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{id}/blocks/{image.Id()}?rowVersion={Uri.EscapeDataString(image.GetProperty("rowVersion").GetString()!)}", null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var now = DateTime.UtcNow;
        await app.Factory.SweepImagesAsync(now);
        await app.Factory.SweepImagesAsync(now.AddDays(2));
        (await app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(key, Ct)).Should().BeTrue("a version keeps the files of its blocks");

        // Restoring brings the block back with its file, and stores no copy.
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/versions/{number}/restore", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Ed.FileAsync($"/pages/{id}/blocks/{image.Id()}/image")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Vic.FileAsync($"/pages/{id}/blocks/{image.Id()}/image")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await GuideData.QueryAsync(app.Factory, db => db.Blobs.CountAsync(Ct))).Should().Be(files, "versions share files: a restore stores none");
    }

    [Fact]
    public async Task Pages_have_a_status_and_publishing_one_keeps_a_version_EDT_12()
    {
        var id = (await Ed.CreatePageAsync("Leave policy", app.Handbook.Id)).Id();
        var page = await Ed.GetPageAsync(id);
        page.GetProperty("status").GetString().Should().Be("Draft", "a new page is a draft");
        await Ed.AddBlockAsync(id, "Text", new { html = "<p>Twenty days.</p>" });

        (await Vic.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = (await Ed.GetPageAsync(id)).GetProperty("rowVersion").GetString(), status = "Published" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var saved = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = (await Ed.GetPageAsync(id)).GetProperty("rowVersion").GetString(), status = "Published" }));
        saved.GetProperty("status").GetString().Should().Be("Published");
        (await Ed.GetPageAsync(id)).GetProperty("status").GetString().Should().Be("Published");
        var published = (await VersionsAsync(Ed, id))[0];
        (published.GetProperty("kind").GetString(), published.GetProperty("stepCount").GetInt32()).Should().Be(("Published", 1));
        (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AnyAsync(m => m.Type == "page.published" && m.PayloadJson.Contains(id.ToString()), Ct))).Should().BeTrue();
        (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AnyAsync(m => m.Type == "page.status_changed" && m.PayloadJson.Contains(id.ToString()), Ct))).Should().BeTrue();

        // The library filters pages by status as it does guides; the editor shows the status. LIB-02 (ADR 0080): Full-Text
        // Search indexes the page in the background, so the first search waits for it.
        var found = await ListAsync(Ed, "status=Published&q=Leave");
        for (var waited = 0; !found.Contains(id) && waited < 90; waited++)
        {
            await Task.Delay(500, Ct);
            found = await ListAsync(Ed, "status=Published&q=Leave");
        }

        found.Should().Equal(id);
        (await ListAsync(Ed, "status=Draft&q=Leave")).Should().BeEmpty();
        (await Ed.OpenAsync($"/pages/{id}/edit")).QuerySelector("#page-status option[selected]")!.GetAttribute("value").Should().Be("Published");
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = (await Ed.GetPageAsync(id)).GetProperty("rowVersion").GetString(), status = "Unknown" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task In_a_folder_requiring_approvals_readers_get_the_published_version_while_editors_change_the_page_COL_04()
    {
        var folder = await app.Factory.CreateFolderAsync(app.WorkspaceId, app.OliveId, "Policies");
        var id = (await Ed.CreatePageAsync("Expenses policy", folder.Id)).Id();
        var text = await Ed.AddBlockAsync(id, "Text", new { html = "<p>Twenty days.</p>" });
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = (await Ed.GetPageAsync(id)).GetProperty("rowVersion").GetString(), status = "Published" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var waiting = (await Ed.CreatePageAsync("Expenses draft", folder.Id)).Id();
        await Ed.AddBlockAsync(waiting, "Text", new { html = "<p>Not yet.</p>" });

        // The folder starts requiring approvals: the published page stays as readers saw it; the draft is held back.
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{folder.Id}/approvals", new { requiredApprovals = 1 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();
        var shown = (await Ed.GetPageAsync(id)).GetProperty("publishedVersionNumber").GetInt32();
        await Ed.UpdatedBlockAsync(id, text, new { html = "<p>Thirty days.</p>" });
        var drawing = await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "Image", new { text = "New form" }), GuideData.Screenshot(unique: true), "form.png", "image/png");

        var read = await Vic.GetPageAsync(id);
        read.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("html").GetString()).Should().Equal("<p>Twenty days.</p>");
        read.GetProperty("shownVersionNumber").GetInt32().Should().Be(shown);
        (await Vic.HtmlAsync($"/pages/{id}")).Should().Contain("Twenty days.").And.NotContain("Thirty days.");
        (await Vic.GetAsync($"/pages/{id}/blocks/{drawing.Id()}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the image is only in the draft");
        var edited = await Ed.GetPageAsync(id);
        edited.GetProperty("blocks")[0].GetProperty("html").GetString().Should().Be("<p>Thirty days.</p>");
        edited.TryGetProperty("shownVersionNumber", out var none).Should().BeTrue();
        none.ValueKind.Should().Be(JsonValueKind.Null, "editors read the page itself");
        (await Ed.HtmlAsync($"/pages/{id}")).Should().Contain("Thirty days.");
        (await Ed.FileAsync($"/pages/{id}/blocks/{drawing.Id()}/image")).StatusCode.Should().Be(HttpStatusCode.OK);

        // The page never published waits for its first approval: nothing for readers, anywhere.
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{waiting}", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Vic.OpenAsync($"/pages/{waiting}")).QuerySelector("#not-published").Should().NotBeNull();
        (await Vic.HtmlAsync($"/pages/{waiting}")).Should().NotContain("Not yet.");

        // LIB-02: the full-text index takes in new pages in the background, and the words readers find apart from the draft's.
        var (readers, editors) = (await ListAsync(Vic, "q=Expenses"), await ListAsync(Ed, "q=Expenses"));
        for (var i = 0; i < 90 && (readers.Count < 1 || editors.Count < 2); i++)
        {
            await Task.Delay(500, Ct);
            (readers, editors) = (await ListAsync(Vic, "q=Expenses"), await ListAsync(Ed, "q=Expenses"));
        }

        readers.Should().Equal(id);
        editors.Should().BeEquivalentTo([id, waiting]);

        // A new title stays with the draft: readers' library keeps the published one.
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = (await Ed.GetPageAsync(id)).GetProperty("rowVersion").GetString(), title = "Expenses policy, revised" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await TitlesAsync(Vic, "q=Expenses")).Should().Equal("Expenses policy");
        (await TitlesAsync(Ed, "q=Expenses")).Should().Contain("Expenses policy, revised");
        (await Vic.GetPageAsync(id)).GetProperty("title").GetString().Should().Be("Expenses policy");

        // A review publishes such a page: the status alone cannot. Back to Draft takes it from readers.
        var current = (await Ed.GetPageAsync(id)).GetProperty("rowVersion").GetString();
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = current, status = "InReview" }).RefusedAsync())
            .Should().Contain("This page's folder requires approvals: send the page for review to publish it.");
        (await Ed.OpenAsync($"/pages/{id}/edit")).QuerySelector("#page-status option[value=Published]")!.HasAttribute("disabled").Should().BeTrue();
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = current, status = "Draft" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Vic.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{id}", null, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListAsync(Vic, "q=Expenses")).Should().BeEmpty();

        // Without approvals, readers read the pages as they are again.
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{folder.Id}/approvals", new { requiredApprovals = 0 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Vic.GetPageAsync(id)).GetProperty("blocks")[0].GetProperty("html").GetString().Should().Be("<p>Thirty days.</p>");
        (await Vic.GetAsync($"/pages/{waiting}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_pages_link_embed_and_exports_give_readers_the_published_version_and_nothing_before_it_COL_04()
    {
        var folder = await app.Factory.CreateFolderAsync(app.WorkspaceId, app.OliveId, "Linked policies");
        (await Olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{folder.Id}/approvals", new { requiredApprovals = 1 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var id = (await Ed.CreatePageAsync("Travel policy", folder.Id)).Id();
        var text = await Ed.AddBlockAsync(id, "Text", new { html = "<p>Book economy class.</p>" });
        var eve = await app.Factory.UserIdAsync(PageVersionFixture.Eve);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/access/users/{eve}", new { level = "Edit" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var link = await JsonAsync(Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{id}/link", new { access = "Anyone" }), HttpStatusCode.Created);
        var token = link.GetProperty("url").GetString()!.Split('/')[^1];
        using var visitor = new TestBrowser(app.Factory);

        // Never published: the link and the embed answer 404, and a reader's export says why there is none.
        (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await visitor.GetAsync($"/embed/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var asked = await Vic.RequestPageExportAsync(id, "Html");
        asked.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
        var waiting = (await Vic.Client.GetFromJsonAsync<ExportDto>(asked.Headers.Location, Ct))!;
        (waiting.Status, waiting.FailureReason).Should().Be(("Failed", "This page is waiting for approval; it can be exported once a version of it is approved."));

        // Eve approves it; then Ed changes the page and its title.
        var url = $"/api/v1/pages/{id}/reviews";
        await JsonAsync(Ed.SendJsonAsync(HttpMethod.Post, url, new { reviewerIds = new[] { eve } }), HttpStatusCode.Created);
        var open = (await JsonAsync(Ed.SendJsonAsync(HttpMethod.Get, $"{url}/current", null, antiforgery: false))).GetProperty("open");
        (await JsonAsync(Eve.SendJsonAsync(HttpMethod.Post, $"{url}/{open.GetProperty("id").GetGuid()}/approve", new { }))).GetProperty("published").GetBoolean().Should().BeTrue();
        await Ed.UpdatedBlockAsync(id, text, new { html = "<p>Book business class.</p>" });
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{id}", new { rowVersion = (await Ed.GetPageAsync(id)).GetProperty("rowVersion").GetString(), title = "Travel policy, draft" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // The link and the embed show the published version.
        var shared = await visitor.OpenAsync($"/s/{token}");
        (shared.QuerySelector("#shared-page h1")!.TextContent, shared.QuerySelector(".page-text")!.TextContent).Should().Be(("Travel policy", "Book economy class."));
        shared.DocumentElement.OuterHtml.Should().NotContain("business class").And.NotContain("Travel policy, draft");
        var embedded = await visitor.OpenAsync($"/embed/{token}");
        (embedded.QuerySelector("#embedded-page h1")!.TextContent, embedded.QuerySelector(".page-text")!.TextContent).Should().Be(("Travel policy", "Book economy class."));
        embedded.DocumentElement.OuterHtml.Should().NotContain("business class").And.NotContain("Travel policy, draft");

        // A reader's export is of the published version, in every format pages have.
        var (htmlExport, _, html) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestPageExportAsync(id, "Html"));
        htmlExport.FileName.Should().Be("Travel policy.html");
        Encoding.UTF8.GetString(html).Should().Contain("<h1>Travel policy</h1>").And.Contain("Book economy class.").And.NotContain("business class").And.NotContain("Travel policy, draft");
        var (_, _, zip) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestPageExportAsync(id, "Markdown"));
        var markdown = Encoding.UTF8.GetString(Exports.ZipEntries(zip).Single(e => e.Key == "page.md").Value);
        markdown.Should().StartWith("# Travel policy\n\n").And.Contain("Book economy class.").And.NotContain("business class");
        var (_, _, docx) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestPageExportAsync(id, "Word"));
        using (var word = WordprocessingDocument.Open(new MemoryStream(docx), isEditable: false))
        {
            word.MainDocumentPart!.Document!.Body!.InnerText.Should().Contain("Travel policy").And.Contain("Book economy class.").And.NotContain("business class").And.NotContain("Travel policy, draft");
        }

        var (_, _, pdf) = await Exports.ExportAsync(app.Factory, Vic.Client, () => Vic.RequestPageExportAsync(id, "Pdf"));
        Exports.PdfText(pdf).Should().Contain("Travel policy").And.Contain("Book economy class.").And.NotContain("business class").And.NotContain("Travel policy, draft");

        // Someone who can edit the page exports it as it is.
        var (_, _, edited) = await Exports.ExportAsync(app.Factory, Ed.Client, () => Ed.RequestPageExportAsync(id, "Markdown"));
        Encoding.UTF8.GetString(Exports.ZipEntries(edited).Single(e => e.Key == "page.md").Value).Should().StartWith("# Travel policy, draft\n\n").And.Contain("Book business class.");
    }

    private static async Task<List<JsonElement>> VersionsAsync(TestBrowser browser, Guid pageId) =>
        [.. (await JsonAsync(browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{pageId}/versions", null, antiforgery: false))).EnumerateArray()];

    private static Task<JsonElement> DiffAsync(TestBrowser browser, Guid pageId, int number, int? with = null) =>
        JsonAsync(browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{pageId}/versions/{number}/diff" + (with is { } n ? $"?with={n}" : string.Empty), null, antiforgery: false));

    /// <summary>One side of a compared text: what it was without the words that came, or what it is without those that went.</summary>
    private static string Side(JsonElement spans, string without) =>
        string.Concat(spans.EnumerateArray().Where(s => s.GetProperty("kind").GetString() != without).Select(s => s.GetProperty("text").GetString()));

    private static List<(string, string)> Spans(JsonElement spans) =>
        [.. spans.EnumerateArray().Select(s => (s.GetProperty("kind").GetString()!, s.GetProperty("text").GetString()!))];

    private static Task<JsonElement> VersionAsync(TestBrowser browser, Guid pageId, int number) =>
        JsonAsync(browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{pageId}/versions/{number}", null, antiforgery: false));

    private static async Task<List<Guid>> ListAsync(TestBrowser browser, string query)
    {
        var list = await JsonAsync(browser.SendJsonAsync(HttpMethod.Get, "/api/v1/pages?" + query, null, antiforgery: false));
        return [.. list.EnumerateArray().Select(p => p.GetProperty("id").GetGuid())];
    }

    private static async Task<List<string>> TitlesAsync(TestBrowser browser, string query)
    {
        var list = await JsonAsync(browser.SendJsonAsync(HttpMethod.Get, "/api/v1/pages?" + query, null, antiforgery: false));
        return [.. list.EnumerateArray().Select(p => p.GetProperty("title").GetString()!)];
    }

    private static async Task<JsonElement> JsonAsync(Task<HttpResponseMessage> sending, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = await sending;
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
