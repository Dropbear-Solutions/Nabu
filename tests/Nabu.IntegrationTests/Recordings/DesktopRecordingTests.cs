using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using static Nabu.IntegrationTests.Recordings.Recorder;

namespace Nabu.IntegrationTests.Recordings;

/// <summary>
/// DSK-01 to DSK-07 (ADR 0068) with <c>Features:DesktopUpload</c> on: the Windows desktop recorder signs in through a
/// loopback address (RFC 8252), records through recording API v1.1 with <c>source: desktop</c>, and its steps become a
/// guide that names apps and controls. PRV-01 holds whatever it sends; an excluded app never has a screenshot; desktop
/// fields are refused in a browser recording and the other way round. With the flag off (the default), see
/// <see cref="RecordingApiV11Tests.The_desktop_source_is_reserved_and_other_sources_are_refused"/> and
/// <see cref="DesktopRecorderOffTests"/>.
/// </summary>
public sealed class DesktopRecordingTests(DesktopRecorderFixture app) : IClassFixture<DesktopRecorderFixture>
{
    private const string PasswordSentinel = "Pa55-Sentinel-desk-8e1f";
    private const string KeePassSentinel = "Vault-Sentinel-desk-30aa";

    private static readonly object Notepad = new { processName = "notepad.exe", name = "Notepad", windowTitle = "Untitled - Notepad" };
    private static readonly object TestApp = new { processName = "Nabu.Recorder.TestApp", name = "Nabu test app", windowTitle = "Sign in" };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_desktop_recorder_signs_in_through_a_loopback_address_on_any_port_and_nowhere_else()
    {
        var browser = app.Browser(DesktopRecorderFixture.Olive);
        var refreshTokens = new List<string>();

        foreach (var port in new[] { 50123, 61999 })
        {
            var (code, verifier, redirect) = await DesktopRecorderFixture.AuthorizeAsync(browser, port);
            var tokens = await app.ExchangeAsync(code, verifier, redirect);
            tokens.StatusCode.Should().Be(HttpStatusCode.OK, await tokens.Content.ReadAsStringAsync(Token));
            var body = await tokens.Content.ReadFromJsonAsync<JsonElement>(Token);
            body.GetProperty("refresh_token").GetString().Should().NotBeNullOrEmpty("the recorder keeps signed in (DPAPI)");
            refreshTokens.Add(body.GetProperty("refresh_token").GetString()!);
            using var api = app.Factory.BearerClient(body.GetProperty("access_token").GetString()!);
            (await api.GetAsync(new Uri("/api/v1/me", UriKind.Relative), Token)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // A code goes only to the loopback address it was asked for, and is redeemed only with it.
        var (other, otherVerifier, _) = await DesktopRecorderFixture.AuthorizeAsync(browser, 50200);
        (await app.ExchangeAsync(other, otherVerifier, "http://127.0.0.1:50201/")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        foreach (var redirect in new[] { "http://localhost:50123/", "https://127.0.0.1:50123/", "http://127.0.0.1:50123/callback", "http://evil.example/", "http://127.0.0.2:50123/" })
        {
            var response = await browser.GetAsync(DesktopRecorderFixture.Authorize(redirect, "verifier-verifier-verifier-verifier-verifier"));
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, redirect);
            response.Headers.Location.Should().BeNull(redirect);
        }

        (await app.RefreshAsync(refreshTokens[0])).StatusCode.Should().Be(HttpStatusCode.OK);

        // The person sees the recorder among their signed-in devices and signs it out there.
        var sessions = await browser.OpenAsync("/Account/Sessions");
        sessions.QuerySelectorAll("#extension-list li").Should().NotBeEmpty()
            .And.OnlyContain(li => li.TextContent.Contains("Nabu desktop recorder", StringComparison.Ordinal));
        while (browser.Page!.QuerySelector("#extension-list form") is not null)
        {
            await browser.SubmitAndFollowAsync("#extension-list form");
            browser.Messages().Should().Contain("The desktop recorder is signed out.");
        }

        foreach (var refreshToken in refreshTokens)
        {
            (await app.RefreshAsync(refreshToken)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task The_server_says_it_takes_desktop_recordings()
    {
        using var anonymous = new TestBrowser(app.Factory);
        var info = await anonymous.Client.GetFromJsonAsync<JsonElement>(new Uri("/api/v1/server-info", UriKind.Relative), Token);

        info.GetProperty("desktopRecorder").GetBoolean().Should().BeTrue();
        info.GetProperty("apiMinorVersion").GetInt32().Should().BeGreaterThanOrEqualTo(4);
    }

    [Fact]
    public async Task A_desktop_recording_becomes_a_guide_that_names_apps_and_controls_and_never_keeps_a_password_or_an_excluded_apps_screen()
    {
        await app.Factory.SetAutoZoomAsync(DesktopRecorderFixture.Acme, on: false);
        using var ed = await app.RecorderAsync(DesktopRecorderFixture.Ed);
        var id = await StartDesktopAsync(ed);
        var password = Control("Password", "Edit", "PasswordBox", isPassword: true);
        var steps = new (object Event, byte[]? Image)[]
        {
            (Desktop(1, "input", Notepad, Control("File name:", "Edit", "1001"), value: "report.txt"), Screenshot()),
            (Desktop(2, "click", Notepad, Control("Save", "Button", "1"), point: new { x = 640, y = 360 }), Screenshot()),
            (Desktop(3, "switchWindow", TestApp), Screenshot()),
            (Desktop(4, "click", TestApp, password, point: new { x = 300, y = 200 }), Screenshot()),
            // PRV-01: whatever the client sends for a password control is never kept.
            (Desktop(5, "input", TestApp, password, value: PasswordSentinel), Screenshot()),
            (Desktop(6, "keyPress", TestApp, password, keys: new { key = PasswordSentinel, ctrl = true }), Screenshot()),
            // DSK-07: a screenshot sent with an excluded app is dropped, and so are its window title and controls.
            (Desktop(7, "excludedApp", new { processName = "KeePassXC.exe", name = "KeePassXC", windowTitle = KeePassSentinel + ".kdbx - KeePassXC" }, Control(KeePassSentinel, "Edit", "Entry")), Screenshot()),
            (Desktop(8, "click", TestApp, Control("Sign in", "Button", "SignIn"), point: new { x = 640, y = 600 }), Screenshot()),
        };
        var ids = new List<Guid>();
        foreach (var (e, image) in steps)
        {
            var stepId = Guid.NewGuid();
            ids.Add(stepId);
            var response = await PutStepAsync(ed, id, stepId, e, image);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
        }

        var excluded = await PutStepAsync(ed, id, ids[6], steps[6].Event, Screenshot());
        (await excluded.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("hasImage").GetBoolean().Should().BeFalse();
        var rows = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.Where(e => e.RecordingId == id).OrderBy(e => e.Sequence).ToListAsync(Token));
        rows.Should().HaveCount(8);
        rows.Should().NotContain(r => r.EventJson.Contains(PasswordSentinel, StringComparison.Ordinal) || r.EventJson.Contains(KeePassSentinel, StringComparison.Ordinal));
        rows[6].ImageBlobKey.Should().BeNull("an excluded app is never captured");
        (await GuideData.QueryAsync(app.Factory, db => db.Recordings.SingleAsync(r => r.Id == id, Token))).Source.Should().Be(RecordingSource.Desktop);

        (await CompleteV11Async(ed, id, [.. ids])).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
        var recording = await GetAsync(ed, id);
        recording.Status.Should().Be("Complete", recording.FailureReason);

        var guide = await GuideData.QueryAsync(app.Factory, db => db.Steps.Where(s => s.GuideId == recording.GuideId).OrderBy(s => s.SortOrder).ToListAsync(Token));
        guide.Select(s => (s.Kind, s.InstructionText)).Should().Equal(
            (StepKind.Section, "Notepad"),
            (StepKind.Step, "Type \"report.txt\" into File name:"),
            (StepKind.Step, "Click the Save button in Notepad"),
            (StepKind.Section, "Nabu test app"),
            (StepKind.Step, "Switch to Nabu test app"),
            (StepKind.Step, "Enter your password in Password"),
            (StepKind.Step, "Used KeePassXC"),
            (StepKind.Step, "Click the Sign in button in Nabu test app"));
        var used = guide.Single(s => s.ActionType == StepActionType.UsedApp);
        (used.ImageBlobKey, used.PageTitle, used.NeedsReview).Should().Be((null, null, true));
        used.TargetJson.Should().Be("""{"app":{"processName":"KeePassXC","name":"KeePassXC"}}""", "only the app's names are kept");
        guide.Where(s => s.Kind == StepKind.Step && s.ActionType != StepActionType.UsedApp).Should().AllSatisfy(s => s.ImageBlobKey.Should().NotBeNull());
        guide.Should().AllSatisfy(s => s.PageUrl.Should().BeNull("a desktop step has no address"));
        var save = guide.Single(s => s.InstructionText == "Click the Save button in Notepad");
        save.InstructionHtml.Should().Be("<p>Click the <strong>Save</strong> button in <strong>Notepad</strong></p>");
        using (var target = JsonDocument.Parse(save.TargetJson!))
        {
            target.RootElement.GetProperty("app").GetProperty("processName").GetString().Should().Be("notepad");
            target.RootElement.GetProperty("control").GetProperty("controlType").GetString().Should().Be("Button");
        }

        (await FindInDatabaseAsync(PasswordSentinel)).Should().BeEmpty();
        (await FindInDatabaseAsync(KeePassSentinel)).Should().BeEmpty();
        FilesContaining(PasswordSentinel).Should().BeEmpty();
        app.Factory.Logs.AllText.Should().NotContain(PasswordSentinel).And.NotContain(KeePassSentinel);
    }

    [Fact]
    public async Task Desktop_fields_belong_only_to_desktop_recordings_and_the_v0_1_upload_is_for_the_extension()
    {
        using var ed = await app.RecorderAsync(DesktopRecorderFixture.Ed);
        var desktop = await StartDesktopAsync(ed);
        var browser = await StartV11Async(ed);

        await AssertInvalidAsync(await PutStepAsync(ed, browser, Guid.NewGuid(), Desktop(1, "click", Notepad, Control("Save", "Button", "1")), Screenshot()), "event");
        await AssertInvalidAsync(await PutStepAsync(ed, desktop, Guid.NewGuid(), V2(Click(1, "Save", "#save"), order: 1), Screenshot()), "event");
        await AssertInvalidAsync(await PutStepAsync(ed, desktop, Guid.NewGuid(), Desktop(2, "navigate", Notepad), Screenshot()), "event");
        await AssertInvalidAsync(await PutStepAsync(ed, desktop, Guid.NewGuid(), Desktop(3, "click", new { processName = "notepad", windowTitle = "x" }, capture: new { mode = "everything", scale = 1 }), Screenshot()), "event");
        await AssertInvalidAsync(await UploadAsync(ed, desktop, Click(1, "Save", "#save"), Screenshot()), "event");

        (await Recorder.EventCountAsync(app.Factory, desktop)).Should().Be(0);
        (await Recorder.EventCountAsync(app.Factory, browser)).Should().Be(0);
    }

    [Fact]
    public async Task A_viewer_cannot_record_from_the_desktop_either()
    {
        using var vic = await app.RecorderAsync(DesktopRecorderFixture.Vic);

        var response = await SendStartV11Async(vic, new { source = "desktop", clientId = Guid.NewGuid() });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static async Task<Guid> StartDesktopAsync(HttpClient client)
    {
        var response = await SendStartV11Async(client, new { source = "desktop", clientId = Guid.NewGuid() });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));
        return (await response.Content.ReadFromJsonAsync<RecordingDto>(Token))!.Id;
    }

    /// <summary>An event of format version 2 as the desktop recorder sends it: physical pixels of a 1280×720 capture at 100 %.</summary>
    private static Dictionary<string, object?> Desktop(
        int order, string type, object app, object? control = null, object? point = null, string? value = null, object? keys = null, object? capture = null)
    {
        var e = new Dictionary<string, object?>
        {
            ["version"] = 2,
            ["order"] = order,
            ["type"] = type,
            ["timestamp"] = DateTimeOffset.UtcNow.AddMinutes(-10).AddSeconds(order * 5).ToString("O"),
            ["viewport"] = new { width = 1280, height = 720 },
            ["devicePixelRatio"] = 1,
            ["app"] = app,
            ["capture"] = capture ?? new { mode = "window", scale = 1 },
        };
        Add(e, "control", control);
        Add(e, "point", point);
        Add(e, "value", value);
        Add(e, "keys", keys);
        return e;

        static void Add(Dictionary<string, object?> e, string name, object? value)
        {
            if (value is not null)
            {
                e[name] = value;
            }
        }
    }

    private static object Control(string name, string controlType, string automationId, bool isPassword = false) => new
    {
        name,
        controlType,
        automationId,
        isPassword,
        boundingBox = new { x = 600, y = 340, width = 80, height = 40 },
    };

    private static async Task AssertInvalidAsync(HttpResponseMessage response, string field)
    {
        var body = await response.Content.ReadAsStringAsync(Token);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue(body);
    }

    /// <summary>Every text column of every table that contains <paramref name="needle"/>.</summary>
    private async Task<List<string>> FindInDatabaseAsync(string needle)
    {
        var columns = await GuideData.QueryAsync(app.Factory, db => db.Database.SqlQueryRaw<RecordingApiTests.ColumnRef>(
                """
                SELECT c.TABLE_SCHEMA AS [Schema], c.TABLE_NAME AS [Table], c.COLUMN_NAME AS [Column]
                FROM INFORMATION_SCHEMA.COLUMNS c
                JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
                WHERE t.TABLE_TYPE = 'BASE TABLE' AND c.DATA_TYPE IN ('nvarchar', 'varchar', 'nchar', 'char', 'ntext', 'text')
                """)
            .ToListAsync(Token));

        var hits = new List<string>();
        foreach (var c in columns)
        {
            var sql = $"SELECT COUNT(*) AS [Value] FROM [{c.Schema}].[{c.Table}] WHERE CAST([{c.Column}] AS nvarchar(max)) LIKE {{0}}";
            var count = await GuideData.QueryAsync(app.Factory, db => db.Database.SqlQueryRaw<int>(sql, $"%{needle}%").SingleAsync(Token));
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
}

/// <summary>
/// DSK-06 with <c>Features:DesktopUpload</c> off (the default): the desktop recorder cannot sign in, and the server says
/// it takes no desktop recordings, exactly as before the recorder existed.
/// </summary>
public sealed class DesktopRecorderOffTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_desktop_recorder_cannot_sign_in_and_the_server_says_it_takes_no_desktop_recordings()
    {
        var browser = app.Browser(GuideFixture.Ed);

        var authorize = await browser.GetAsync(DesktopRecorderFixture.Authorize("http://127.0.0.1:50123/", "verifier-verifier-verifier-verifier-verifier"));

        authorize.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        authorize.Headers.Location.Should().BeNull();
        using var anonymous = new TestBrowser(app.Factory);
        var info = await anonymous.Client.GetFromJsonAsync<JsonElement>(new Uri("/api/v1/server-info", UriKind.Relative), Token);
        info.GetProperty("desktopRecorder").GetBoolean().Should().BeFalse();
    }
}
