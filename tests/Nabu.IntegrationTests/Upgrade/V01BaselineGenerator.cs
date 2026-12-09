using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Storage;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Recordings;

namespace Nabu.IntegrationTests.Upgrade;

/// <summary>
/// DEP-13 and ADR 0021: makes the v0.1 baseline in <c>Upgrade/Baselines/v0.1</c> by driving the v0.1 application
/// through the same flows people use (setup, invitations, a recording from the extension, edits, shares, links,
/// exports), then backing up its database and copying its blob store. It only works on the v0.1 code (commit
/// <c>2b11f4c</c>): it refuses to run on a database with later migrations. Run it with
/// <c>NABU_GENERATE_BASELINE=v0.1 dotnet test tests/Nabu.IntegrationTests --filter Category=UpgradeBaseline</c>.
/// </summary>
[Trait("Category", "UpgradeBaseline")]
public sealed class V01BaselineGenerator(SqlServerFixture sql) : IAsyncDisposable
{
    public const string Version = "v0.1";
    public const string Commit = "2b11f4ca82cfad1cfbf2f01dd20408d717275411af0520062990f60f532b26e1";
    public const string LastMigration = "20261206082417_AddExportProgress";
    public const string EnvironmentVariable = "NABU_GENERATE_BASELINE";

    private const string Olive = "owner@example.com";
    private const string Ada = "ada@example.com";
    private const string Ed = "ed@example.com";
    private const string Eve = "eve@example.com";
    private const string Vic = "vic@example.com";
    private const string Mallory = "mallory@globex.example";
    private const string TenantId = "3f1c1b5e-7d0a-4b7e-9a51-2c3d4e5f6a7b";

    private readonly Dictionary<string, TestBrowser> _browsers = [];
    private readonly List<BaselineLink> _links = [];
    private NabuAppFactory? _factory;

    private NabuAppFactory Factory => _factory ?? throw new InvalidOperationException("The application has not been created.");

    [Fact]
    public async Task Generate_the_v0_1_baseline()
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) != Version)
        {
            Assert.Skip($"Makes the v0.1 upgrade baseline from the v0.1 code. Set {EnvironmentVariable}={Version} on commit 2b11f4c to run it.");
        }

        var database = SqlServerFixture.NewDatabaseName();
        _factory = new NabuAppFactory(sql.ConnectionStringFor(database)) { CaptureEmail = true };
        Factory.AllowExtension();
        Factory.Settings["Storage:Encryption:Enabled"] = "true";
        Factory.Settings["Storage:Encryption:Key"] = Baseline.StorageKeyFor(Version);
        await RefuseLaterCodeAsync();
        await CreatePeopleAsync();
        var recorded = await RecordAndEditAsync();
        var shared = await CreateSharedGuideAsync();
        await CreateOtherGuidesAsync();
        await CreateLinksAsync(recorded, shared);
        await ExportAsync(recorded);
        await StartUnfinishedRecordingAsync();
        await JoinSecondWorkspaceAsync();
        await Factory.RunJobsAsync();

        var manifest = await DescribeAsync();
        var output = Path.Combine(CommonDirectoryPath.GetSolutionDirectory().DirectoryPath, "tests", "Nabu.IntegrationTests", "Upgrade", "Baselines", Version);
        Directory.CreateDirectory(output);
        await File.WriteAllBytesAsync(Path.Combine(output, Baseline.DatabaseFile), await Baseline.BackupAsync(sql, database), TestContext.Current.CancellationToken);
        var blobs = Path.Combine(output, Baseline.BlobsFile);
        File.Delete(blobs);
        ZipFile.CreateFromDirectory(Factory.BlobRoot, blobs, CompressionLevel.SmallestSize, includeBaseDirectory: false);
        await File.WriteAllTextAsync(Path.Combine(output, Baseline.ManifestFile), JsonSerializer.Serialize(manifest, Baseline.Json) + "\n", TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    private async Task RefuseLaterCodeAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var migrations = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);
        migrations.Last().Should().Be(LastMigration, "the v0.1 baseline must be made by the v0.1 code, not a later version");
    }

    /// <summary>Acme: an owner, an admin, two editors, a viewer, a pending and a withdrawn invitation. Globex: one owner.</summary>
    private async Task CreatePeopleAsync()
    {
        var owner = new TestBrowser(Factory);
        await owner.SetupOwnerAsync(Factory, Olive, "Acme");
        _browsers[Olive] = owner;
        _browsers[Ada] = await owner.AddMemberAsync(Factory, Ada, WorkspaceRole.Admin, "Ada Admin");
        _browsers[Ed] = await owner.AddMemberAsync(Factory, Ed, WorkspaceRole.Editor, "Ed Editor");
        _browsers[Eve] = await owner.AddMemberAsync(Factory, Eve, WorkspaceRole.Editor, "Eve Editor");
        _browsers[Vic] = await owner.AddMemberAsync(Factory, Vic, WorkspaceRole.Viewer, "Vic Viewer");
        await owner.InviteAsync(Factory, "pending@example.com", WorkspaceRole.Editor);
        await owner.InviteAsync(Factory, "withdrawn@example.com", WorkspaceRole.Viewer);
        var withdrawn = await GuideData.QueryAsync(Factory, db => db.Invitations.Where(i => i.Email == "withdrawn@example.com").Select(i => i.Id).SingleAsync(TestContext.Current.CancellationToken));
        await owner.OpenAsync("/Workspace/Members");
        (await owner.PostAsync($"/Workspace/Members?handler=Revoke&invitationId={withdrawn}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // ADM-02: a logo; USR-01: a profile picture, a time zone and a culture.
        await owner.OpenAsync("/Workspace/Settings");
        (await owner.SubmitAsync("form[action*='handler=Logo']", file: ("logo", "logo.png", TestImages.Png(600, 200), "image/png"))).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var ed = _browsers[Ed];
        await ed.OpenAsync("/Account/Profile");
        (await ed.SubmitAsync("form[action*='handler=Avatar']", file: ("avatar", "me.png", TestImages.Png(300, 300), "image/png"))).StatusCode.Should().Be(HttpStatusCode.Redirect);
        await GuideData.ExecuteAsync(Factory, async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Email == Ed, TestContext.Current.CancellationToken);
            user.TimeZone = "Australia/Sydney";
            user.Culture = "en-AU";
        });

        // SEC-16: a Microsoft sign-in linked to Vic, and Acme linked to the organisation's tenant.
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
            var vic = await users.FindByEmailAsync(Vic);
            (await users.AddLoginAsync(vic!, new UserLoginInfo("Microsoft", $"{TenantId}:9a8b7c6d-5e4f-3a2b-1c0d-9e8f7a6b5c4d", "Microsoft"))).Succeeded.Should().BeTrue();
        }

        await GuideData.ExecuteAsync(Factory, async db => (await db.Workspaces.SingleAsync(w => w.Name == "Acme", TestContext.Current.CancellationToken)).EntraTenantId = TenantId);

        await Factory.CreateOwnerOfNewWorkspaceAsync(Mallory, "Globex");
        var mallory = new TestBrowser(Factory);
        (await mallory.SignInAsync(Mallory)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        _browsers[Mallory] = mallory;
    }

    /// <summary>A guide recorded with the extension's API (CAP-08), then edited as the editor would (EDT-01 to EDT-05).</summary>
    private async Task<Guid> RecordAndEditAsync()
    {
        var ed = _browsers[Ed];
        using var extension = Factory.BearerClient(await Factory.AccessTokenAsync(ed));
        var recording = await Recorder.RecordGuideAsync(Factory, extension,
            Recorder.Navigate(1),
            Recorder.Click(2, "New expense", "#new-expense"),
            Recorder.Input(3, "Amount", "#amount", "42.50"),
            Recorder.Input(4, "Password", "#password", null, "password", "current-password", masked: true),
            Select(5, "Category", "#category", "Travel"),
            Check(6, "Billable", "#billable", true),
            Recorder.Click(7, "Submit expense", "#submit"));
        recording.Status.Should().Be("Complete");
        var guideId = recording.GuideId!.Value;

        var guide = await SendAsync(ed, HttpMethod.Get, $"/api/v1/guides/{guideId}", null, HttpStatusCode.OK);
        await SendAsync(ed, HttpMethod.Patch, $"/api/v1/guides/{guideId}", new
        {
            rowVersion = guide.GetProperty("rowVersion").GetString(),
            title = "Submit a travel expense",
            descriptionHtml = "<p>For <strong>travel</strong> claims over $50.</p>",
            status = "Published",
        }, HttpStatusCode.OK);

        var steps = (await GetStepsAsync(ed, guideId)).ToList();
        var withImage = steps.First(s => s.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.Object);
        var withImageId = withImage.GetProperty("id").GetGuid();
        await SendAsync(ed, HttpMethod.Patch, $"/api/v1/guides/{guideId}/steps/{withImageId}", new
        {
            rowVersion = withImage.GetProperty("rowVersion").GetString(),
            instructionHtml = "<p>Click <strong>New expense</strong> at the top of the page.</p>",
            view = new
            {
                version = 1,
                highlight = new { x = 100, y = 50, width = 80, height = 30 },
                highlightVisible = true,
                crop = new { x = 0, y = 0, width = 960, height = 540 },
                blurs = new[] { new { x = 600, y = 20, width = 200, height = 40 }, new { x = 10, y = 400, width = 300, height = 60 } },
            },
        }, HttpStatusCode.OK);

        var duplicate = await SendAsync(ed, HttpMethod.Post, $"/api/v1/guides/{guideId}/steps/{withImageId}/duplicate", null, HttpStatusCode.Created);
        var duplicateStep = duplicate.GetProperty("step");
        await SendAsync(ed, HttpMethod.Delete, $"/api/v1/guides/{guideId}/steps/{duplicateStep.GetProperty("id").GetGuid()}?rowVersion={Uri.EscapeDataString(duplicateStep.GetProperty("rowVersion").GetString()!)}", null, HttpStatusCode.OK);

        var added = await SendAsync(ed, HttpMethod.Post, $"/api/v1/guides/{guideId}/steps", new { afterStepId = (Guid?)null, instructionHtml = "<p>Wait for the approval email.</p><ul><li>It can take a day.</li></ul>" }, HttpStatusCode.Created);
        var manual = added.GetProperty("step");
        await UploadImageAsync(ed, guideId, manual.GetProperty("id").GetGuid(), manual.GetProperty("rowVersion").GetString()!);

        var order = (await GetStepsAsync(ed, guideId)).Select(s => s.GetProperty("id").GetGuid()).ToList();
        (order[^1], order[^2]) = (order[^2], order[^1]);
        await SendAsync(ed, HttpMethod.Put, $"/api/v1/guides/{guideId}/steps/order", new { stepIds = order }, HttpStatusCode.OK);
        return guideId;
    }

    /// <summary>Eve's guide (a blurred region), shared with Ed to edit and with Vic to read (SHR-01).</summary>
    private async Task<Guid> CreateSharedGuideAsync()
    {
        var guide = await Factory.CreateGuideAsync(Eve, "Approve a timesheet");
        var eve = _browsers[Eve];
        foreach (var (email, permission) in new[] { (Ed, "Edit"), (Vic, "View") })
        {
            var userId = await Factory.UserIdAsync(email);
            (await eve.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/shares/{userId}", new { permission })).IsSuccessStatusCode.Should().BeTrue();
        }

        return guide.Id;
    }

    /// <summary>A guide made in the editor and then deleted, an admin's private guide, and a guide in Globex.</summary>
    private async Task CreateOtherGuidesAsync()
    {
        var ed = _browsers[Ed];
        var created = await SendAsync(ed, HttpMethod.Post, "/api/v1/guides", new { title = "Close the month", descriptionHtml = "<p>Finance only.</p>" }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await SendAsync(ed, HttpMethod.Post, $"/api/v1/guides/{id}/steps", new { afterStepId = (Guid?)null, instructionHtml = "<p>Export the ledger.</p>" }, HttpStatusCode.Created);
        (await ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await Factory.CreateTextGuideAsync(Ada, "Reset a user's password", "Admin runbook", ["Open the admin centre", "Choose Reset password"]);
        await Factory.CreateTextGuideAsync(Mallory, "Globex onboarding", "Day one", ["Collect your badge"]);
    }

    /// <summary>SHR-02: an "anyone" link, a workspace link, and a link that was revoked.</summary>
    private async Task CreateLinksAsync(Guid recorded, Guid shared)
    {
        await CreateLinkAsync(_browsers[Ed], recorded, "Anyone");
        var revoked = await CreateLinkAsync(_browsers[Eve], shared, "Workspace");
        (await _browsers[Eve].SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{shared}/link")).IsSuccessStatusCode.Should().BeTrue();
        _links[_links.IndexOf(revoked)] = revoked with { Revoked = true };
        await CreateLinkAsync(_browsers[Eve], shared, "Workspace");
    }

    private async Task<BaselineLink> CreateLinkAsync(TestBrowser browser, Guid guideId, string access)
    {
        var link = await SendAsync(browser, HttpMethod.Put, $"/api/v1/guides/{guideId}/link", new { access }, HttpStatusCode.Created);
        var url = new Uri(link.GetProperty("url").GetString()!);
        var created = new BaselineLink(link.GetProperty("id").GetGuid(), guideId, access, false, url.AbsolutePath.Split('/')[^1]);
        _links.Add(created);
        return created;
    }

    /// <summary>EXP-02 and EXP-09: finished exports kept in the blob store.</summary>
    private async Task ExportAsync(Guid guideId)
    {
        var ed = _browsers[Ed];
        foreach (var format in new[] { "Markdown", "Native" })
        {
            var (export, _, _) = await Exports.ExportAsync(Factory, ed.Client, () => ed.RequestExportAsync(guideId, format));
            export.Status.Should().Be("Succeeded");
        }
    }

    /// <summary>A recording still being uploaded when the server was upgraded.</summary>
    private async Task StartUnfinishedRecordingAsync()
    {
        using var extension = Factory.BearerClient(await Factory.AccessTokenAsync(_browsers[Eve]));
        var id = await Recorder.StartAsync(extension);
        await Recorder.UploadAllAsync(extension, id, Recorder.Navigate(1), Recorder.Click(2, "Timesheets", "#timesheets", "a"));
    }

    /// <summary>USR-11: Ed also belongs to Globex, as a viewer.</summary>
    private async Task JoinSecondWorkspaceAsync()
    {
        var link = await _browsers[Mallory].InviteAsync(Factory, Ed, WorkspaceRole.Viewer);
        var ed = _browsers[Ed];
        await ed.OpenAsync(link);
        TestBrowser.Location(await ed.SubmitAsync("form[action*='handler=Accept']")).Should().Be("/");
    }

    private async Task<BaselineManifest> DescribeAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        var token = TestContext.Current.CancellationToken;

        var users = await db.Users.AsNoTracking().OrderBy(u => u.Email).ToListAsync(token);
        var logins = await db.UserLogins.AsNoTracking().ToListAsync(token);
        var members = await db.WorkspaceMembers.AsNoTracking().ToListAsync(token);
        var guides = await db.Guides.AsNoTracking().OrderBy(g => g.CreatedUtc).ToListAsync(token);
        var steps = await db.Steps.IgnoreQueryFilters().AsNoTracking().OrderBy(s => s.SortOrder).ToListAsync(token);

        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var folder in StorageCleanupTask.Folders)
        {
            await foreach (var blob in blobs.ListAsync(folder, token))
            {
                hashes[blob.Key] = await Baseline.Sha256Async(blobs, blob.Key);
            }
        }

        var access = new List<BaselineAccess>();
        foreach (var (email, browser) in _browsers.OrderBy(b => b.Key, StringComparer.Ordinal))
        {
            foreach (var guide in guides)
            {
                var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}");
                var permission = response.StatusCode == HttpStatusCode.NotFound
                    ? "None"
                    : (await response.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("permission").GetString()!;
                access.Add(new BaselineAccess(email, guide.Id, permission));
            }
        }

        var recordings = await db.Recordings.AsNoTracking().OrderBy(r => r.StartedUtc).ToListAsync(token);
        var events = await db.RecordingEvents.AsNoTracking().GroupBy(e => e.RecordingId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, token);
        var migrations = await db.Database.GetAppliedMigrationsAsync(token);
        var connection = new SqlConnectionStringBuilder(Factory.ConnectionString);

        return new BaselineManifest
        {
            Version = Version,
            Commit = Commit,
            CreatedUtc = DateTime.UtcNow,
            Migrations = [.. migrations],
            PublicBaseUrl = "https://nabu.test",
            StorageKey = Baseline.StorageKeyFor(Version),
            Password = AccountScenarios.Password,
            Users = [.. users.Select(u => new BaselineUser(
                u.Id, u.Email!, u.DisplayName, u.TimeZone, u.Culture, u.PasswordHash is not null, u.AvatarBlobKey,
                [.. logins.Where(l => l.UserId == u.Id).Select(l => $"{l.LoginProvider}:{l.ProviderKey}").Order(StringComparer.Ordinal)],
                [.. members.Where(m => m.UserId == u.Id).OrderBy(m => m.JoinedUtc).Select(m => new BaselineMembership(m.WorkspaceId, m.Role.ToString()))]))],
            Workspaces = [.. (await db.Workspaces.AsNoTracking().OrderBy(w => w.CreatedUtc).ToListAsync(token))
                .Select(w => new BaselineWorkspace(w.Id, w.Name, w.LogoBlobKey, w.DefaultLinkAccess.ToString(), w.EntraTenantId))],
            Invitations = [.. (await db.Invitations.AsNoTracking().OrderBy(i => i.CreatedUtc).ToListAsync(token))
                .Select(i => new BaselineInvitation(i.Id, i.WorkspaceId, i.Email, i.Role.ToString(), i.AcceptedUtc is not null, i.RevokedUtc is not null))],
            Guides = [.. guides.Select(g => new BaselineGuide(
                g.Id, g.WorkspaceId, g.OwnerId, g.Title, g.DescriptionHtml, g.Status.ToString(), g.SourceDomain, g.DeletedUtc is not null,
                [.. steps.Where(s => s.GuideId == g.Id).Select(s => new BaselineStep(
                    s.Id, s.SortOrder, s.ActionType.ToString(), s.InstructionHtml, s.InstructionText, s.PageUrl, s.PageTitle, s.TypedValue,
                    s.ImageBlobKey, s.ImageWidth, s.ImageHeight, s.ViewJson, s.NeedsReview, s.DeletedUtc is not null))]))],
            // Read with SQL: the GuideShares entity no longer exists after v0.1 (ADR 0025), but its table does.
            Shares = [.. (await db.Database.SqlQueryRaw<LegacyShare>("SELECT [GuideId], [UserId], [Permission] FROM [GuideShares]").ToListAsync(token))
                .OrderBy(s => s.GuideId).ThenBy(s => s.UserId).Select(s => new BaselineShare(s.GuideId, s.UserId, ((SharePermission)s.Permission).ToString()))],
            Links = [.. _links],
            Access = access,
            Recordings = [.. recordings.Select(r => new BaselineRecording(r.Id, r.UserId, r.Status.ToString(), r.GuideId, events.GetValueOrDefault(r.Id)))],
            Exports = [.. (await db.ExportFiles.AsNoTracking().OrderBy(e => e.CreatedUtc).ToListAsync(token))
                .Select(e => new BaselineExport(e.Id, e.GuideId!.Value, e.RequestedByUserId, e.Format.ToString(), e.Status.ToString(), e.BlobKey))],
            BlobSha256 = hashes,
            TableRows = new SortedDictionary<string, long>(await Baseline.TableRowsAsync(connection.ConnectionString), StringComparer.Ordinal),
        };
    }

    private sealed record LegacyShare(Guid GuideId, Guid UserId, int Permission);

    private static object Select(int sequence, string label, string selector, string option) => new
    {
        version = 1,
        sequence,
        type = "select",
        timestamp = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero).AddSeconds(sequence * 5).ToString("O"),
        url = Recorder.PageUrl,
        title = "Expenses",
        viewport = new { width = 1280, height = 720 },
        devicePixelRatio = 1,
        target = new { tag = "select", label, selector, boundingBox = new { x = 100, y = 200, width = 200, height = 30 } },
        option,
    };

    private static object Check(int sequence, string label, string selector, bool @checked) => new
    {
        version = 1,
        sequence,
        type = "check",
        timestamp = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero).AddSeconds(sequence * 5).ToString("O"),
        url = Recorder.PageUrl,
        title = "Expenses",
        viewport = new { width = 1280, height = 720 },
        devicePixelRatio = 1,
        target = new { tag = "input", label, selector, inputType = "checkbox", boundingBox = new { x = 100, y = 250, width = 20, height = 20 } },
        @checked,
    };

    private static async Task<IReadOnlyList<JsonElement>> GetStepsAsync(TestBrowser browser, Guid guideId) =>
        [.. (await SendAsync(browser, HttpMethod.Get, $"/api/v1/guides/{guideId}", null, HttpStatusCode.OK)).GetProperty("steps").EnumerateArray()];

    private static async Task<JsonElement> SendAsync(TestBrowser browser, HttpMethod method, string url, object? body, HttpStatusCode expected)
    {
        var response = await browser.SendJsonAsync(method, url, body);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(expected, $"{method} {url}: {text}");
        return string.IsNullOrEmpty(text) ? default : JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static async Task UploadImageAsync(TestBrowser browser, Guid guideId, Guid stepId, string rowVersion)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(TestImages.Png(800, 450));
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "image", "pasted.png");
        form.Add(new StringContent(rowVersion), "rowVersion");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/guides/{guideId}/steps/{stepId}/image", UriKind.Relative)) { Content = form };
        request.Headers.Add("RequestVerificationToken", await browser.AntiforgeryTokenAsync());
        var response = await browser.Client.SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
