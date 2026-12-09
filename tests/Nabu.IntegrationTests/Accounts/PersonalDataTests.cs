using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Ai;
using Nabu.Core.Comments;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Pages;
using Nabu.IntegrationTests.Recordings;
using Nabu.Web.Accounts;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// ADM-09 (ADR 0044): people download their own data, and their data is erased by themselves, by the Owner of the
/// workspace they were deactivated in, or by the server's operator. Erasure anonymises the account (which stays, as
/// guides and the audit log refer to it), deletes what is only theirs, clears their comments and the personal data of
/// their audit entries, and turns mentions of them into plain text; it refuses while they own guides.
/// </summary>
public sealed class PersonalDataTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Ed = "ed@example.com";
    private const string Vic = "vic@example.com";
    private const string Lea = "lea@example.com";

    private NabuAppFactory _factory = null!;
    private TestBrowser _olive = null!;
    private TestBrowser _ed = null!;
    private TestBrowser _vic = null!;
    private SeededGuide _guide = null!;
    private Guid _edsPage;
    private Guid _acme;
    private Guid _oliveId;
    private Guid _edId;
    private Guid _vicId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _factory.AllowExtension();
        _olive = new TestBrowser(_factory);
        await _olive.SetupOwnerAsync(_factory);
        _acme = await _factory.WorkspaceIdAsync("Acme");
        _oliveId = await _factory.UserIdAsync("owner@example.com");
        _edId = await _factory.AddMemberAsync(_acme, Ed, WorkspaceRole.Editor);
        _guide = await _factory.CreateGuideAsync(Ed, "Ordering stationery");
        _edsPage = await _factory.CreatePageAsync(_acme, _edId, "Office supplies");
        _ed = await SignInAsync(Ed);

        // Vic joins through an invitation, as people do, so the audit log has them joining.
        _vic = await _olive.AddMemberAsync(_factory, Vic, WorkspaceRole.Viewer);
        _vicId = await _factory.UserIdAsync(Vic);
        await _factory.GrantAsync(_acme, ItemRef.Guide(_guide.Id), _vicId, AccessLevel.Comment, _oliveId);
        await _vic.OpenAsync("/");
    }

    public async ValueTask DisposeAsync()
    {
        _olive.Dispose();
        _ed.Dispose();
        _vic.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task People_download_everything_Nabu_holds_about_them()
    {
        (await _ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{_guide.Id}/comments", new { body = "Remember the paper size." })).StatusCode.Should().Be(HttpStatusCode.Created);
        await _factory.RunJobsAsync();

        // ADR 0075: the zip has their own files too: their picture, and the screenshots of a recording not yet a guide.
        await _ed.OpenAsync("/Account/Profile");
        (await _ed.SubmitAsync("form[action*='handler=Avatar']", file: ("avatar", "me.png", TestImages.Png(300, 300), "image/png"))).StatusCode.Should().Be(HttpStatusCode.Redirect);
        using var extension = _factory.BearerClient(await _factory.AccessTokenAsync(_ed));
        var recording = await Recorder.StartAsync(extension);
        await Recorder.UploadAllAsync(extension, recording, Recorder.Navigate(1), Recorder.Click(2, "Timesheets", "#timesheets", "a"));

        // AI-07: an AI call made for Ed, and a suggestion Ed asked for, as the AI service records them.
        var suggestionId = Guid.CreateVersion7();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
            db.AiUsage.Add(new AiUsage { WorkspaceId = _acme, UserId = _edId, Feature = AiFeature.StepText, Provider = AiProvider.OpenAiCompatible, Model = "llama3.2", Prompt = "step-text@1", InputTokens = 120, OutputTokens = 30, Succeeded = true, CreatedUtc = DateTime.UtcNow });
            db.AiSuggestions.Add(new AiSuggestion { Id = suggestionId, WorkspaceId = _acme, GuideId = _guide.Id, BatchId = Guid.CreateVersion7(), Kind = AiSuggestionKind.Title, Before = "Ordering stationery", After = "Order stationery", CreatedByUserId = _edId, CreatedUtc = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        var response = await _ed.GetAsync("/Account/Profile?handler=DownloadData");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        response.Content.Headers.ContentDisposition!.FileName!.Trim('"').Should().StartWith("nabu-my-data-").And.EndWith(".zip");
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(Ct)));
        var files = await OwnFilesAsync(_edId, recording);
        zip.Entries.Select(e => e.FullName).Should().Equal([PersonalDataService.DataFileName, .. files.Keys]);
        foreach (var (path, bytes) in files)
        {
            (await ReadAsync(zip.GetEntry(path)!)).Should().Equal(bytes, path + " is the stored file");
        }

        var data = JsonDocument.Parse(await ReadAsync(zip.GetEntry(PersonalDataService.DataFileName)!)).RootElement;
        data.GetProperty("format").GetString().Should().Be("nabu-personal-data");
        data.GetProperty("profile").GetProperty("email").GetString().Should().Be(Ed);
        data.GetProperty("workspaces").EnumerateArray().Select(w => w.GetProperty("workspace").GetString()).Should().Equal("Acme");
        data.GetProperty("guidesOwned").EnumerateArray().Select(g => g.GetProperty("title").GetString()).Should().Equal("Ordering stationery");
        var page = data.GetProperty("pagesOwned").EnumerateArray().Should().ContainSingle().Subject;
        (page.GetProperty("id").GetGuid(), page.GetProperty("title").GetString()).Should().Be((_edsPage, "Office supplies"));
        page.GetProperty("text").EnumerateArray().Select(t => t.GetString()).Should().Contain(["Purpose", "Why this procedure exists and what it achieves."], "what they wrote on it, from the template");
        data.GetProperty("comments").EnumerateArray().Select(c => c.GetProperty("text").GetString()).Should().Equal("Remember the paper size.");
        data.GetProperty("signedInDevices").GetArrayLength().Should().BePositive();
        data.GetProperty("auditEntries").EnumerateArray().Should().Contain(e => e.GetProperty("action").GetString() == "user.signed_in");

        data.GetProperty("recordings").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).Should().Equal(recording);
        var usage = data.GetProperty("aiUsage").EnumerateArray().Should().ContainSingle().Subject;
        (usage.GetProperty("feature").GetString(), usage.GetProperty("model").GetString(), usage.GetProperty("inputTokens").GetInt64()).Should().Be(("StepText", "llama3.2", 120L));
        var suggestion = data.GetProperty("aiSuggestions").EnumerateArray().Should().ContainSingle().Subject;
        (suggestion.GetProperty("id").GetGuid(), suggestion.GetProperty("askedForIt").GetBoolean()).Should().Be((suggestionId, true));
        suggestion.TryGetProperty("after", out _).Should().BeFalse("the suggested text belongs to the guide, not to the person");

        await _factory.RunJobsAsync();
        (await _factory.EventsAsync("user.data_exported")).Should().ContainSingle().Which.Should().Contain(_edId.ToString());

        // The operator's command writes the same zip, to a file or to the standard output, and never over a file.
        var folder = Directory.CreateTempSubdirectory("nabu-test-");
        try
        {
            var file = Path.Combine(folder.FullName, "ed.zip");
            (await PersonalDataCommands.ExportAsync(_factory.Services, Ed, file, Stream.Null, TextWriter.Null)).Should().Be(PersonalDataCommands.Done);
            using (var operatorZip = ZipFile.OpenRead(file))
            {
                operatorZip.Entries.Select(e => e.FullName).Should().Equal([PersonalDataService.DataFileName, .. files.Keys]);
            }

            (await PersonalDataCommands.ExportAsync(_factory.Services, Ed, file, Stream.Null, TextWriter.Null)).Should().Be(PersonalDataCommands.Usage);
            Directory.GetFiles(folder.FullName).Should().Equal(file);
        }
        finally
        {
            folder.Delete(recursive: true);
        }

        using var written = new MemoryStream();
        (await PersonalDataCommands.ExportAsync(_factory.Services, Ed, file: null, written, TextWriter.Null)).Should().Be(PersonalDataCommands.Done);
        PersonalDataExport.Json(written.ToArray()).RootElement.GetProperty("profile").GetProperty("email").GetString().Should().Be(Ed);
    }

    /// <summary>The person's avatar and the recording's screenshots, as the zip names them, with what the store holds.</summary>
    private async Task<Dictionary<string, byte[]>> OwnFilesAsync(Guid userId, Guid recordingId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        var avatar = await db.Users.Where(u => u.Id == userId).Select(u => u.AvatarBlobKey).SingleAsync(Ct);
        var screenshots = await db.RecordingEvents.Where(e => e.RecordingId == recordingId).OrderBy(e => e.Sequence).Select(e => new { e.Sequence, e.ImageBlobKey }).ToListAsync(Ct);
        screenshots.Should().HaveCount(2).And.OnlyContain(s => s.ImageBlobKey != null);
        var files = new Dictionary<string, byte[]> { ["avatar" + Path.GetExtension(avatar!)] = await BytesAsync(blobs, avatar!) };
        foreach (var s in screenshots)
        {
            files[$"recordings/{recordingId}/step-{s.Sequence:D3}{Path.GetExtension(s.ImageBlobKey!)}"] = await BytesAsync(blobs, s.ImageBlobKey!);
        }

        return files;
    }

    private static async Task<byte[]> BytesAsync(IBlobStore blobs, string key)
    {
        await using var stream = (await blobs.OpenReadAsync(key, Ct))!;
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }

    private static async Task<byte[]> ReadAsync(ZipArchiveEntry entry)
    {
        await using var stream = await entry.OpenAsync(Ct);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }

    [Fact]
    public async Task Someone_who_owns_nothing_deletes_their_account_and_nothing_of_them_is_left_but_their_ID()
    {
        // Vic comments, and Ed mentions Vic in a reply.
        var vicComment = await (await _vic.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{_guide.Id}/comments", new { body = "Which supplier?" })).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var threadId = vicComment.GetProperty("comment").GetProperty("id").GetGuid();
        (await _ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{_guide.Id}/comments", new { body = "The usual one, " + MarkdownLite.Mention(_vicId, "vic"), threadId })).StatusCode.Should().Be(HttpStatusCode.Created);
        await _factory.RunJobsAsync();

        var profile = await _vic.OpenAsync("/Account/Profile");
        profile.QuerySelector("#erasure-blockers").Should().BeNull("Vic owns nothing");
        (await _vic.PostAsync("/Account/Profile?handler=DeleteAccount", new Dictionary<string, string?> { ["confirmEmail"] = "someone-else@example.com" })).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await Users<NabuUser>(db => db.Users.SingleAsync(u => u.Id == _vicId, Ct))).ErasedUtc.Should().BeNull("a wrong email confirms nothing");

        await _vic.OpenAsync("/Account/Profile");
        var deleted = await _vic.PostAsync("/Account/Profile?handler=DeleteAccount", new Dictionary<string, string?> { ["confirmEmail"] = Vic });
        TestBrowser.Location(deleted).Should().StartWith("/Account/Login");

        var user = await Users<NabuUser>(db => db.Users.SingleAsync(u => u.Id == _vicId, Ct));
        user.ErasedUtc.Should().NotBeNull();
        user.DisplayName.Should().Be(PersonalDataService.ErasedName(_vicId));
        user.Email.Should().EndWith("@erased.invalid");
        user.PasswordHash.Should().BeNull();
        user.LockoutEnd.Should().Be(DateTimeOffset.MaxValue);
        (await Users(db => db.WorkspaceMembers.IgnoreQueryFilters().AnyAsync(m => m.UserId == _vicId, Ct))).Should().BeFalse();
        (await Users(db => db.Grants.AnyAsync(g => g.PrincipalId == _vicId, Ct))).Should().BeFalse();
        (await Users(db => db.UserSessions.AnyAsync(s => s.UserId == _vicId, Ct))).Should().BeFalse();
        (await Users<Comment>(db => db.Comments.SingleAsync(c => c.Id == threadId, Ct))).Body.Should().BeEmpty("their comments are cleared, so the thread still reads");
        (await Users<Comment>(db => db.Comments.SingleAsync(c => c.ThreadId == threadId, Ct))).Body.Should().Be("The usual one, " + PersonalDataService.ErasedMention);

        using var again = new TestBrowser(_factory);
        TestBrowser.IsRedirect((await again.SignInAsync(Vic)).StatusCode).Should().BeFalse("nobody can sign in as them any more: the sign-in page refuses");
        TestBrowser.Location(await again.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");

        // The audit log keeps their entries, by ID only, with no address or browser.
        await _factory.RunJobsAsync();
        var log = await _olive.OpenAsync("/w/acme/audit?category=Account");
        var rows = log.QuerySelectorAll("#audit-log tbody tr").Where(r => r.TextContent.Contains("Deleted user #" + _vicId.ToString("N")[..8])).ToList();
        rows.Should().NotBeEmpty();
        rows.Should().OnlyContain(r => !r.TextContent.Contains(Vic) && !r.TextContent.Contains("127.0.0.1"));
        (await _factory.EventsAsync("user.erased")).Should().ContainSingle().Which.Should().Contain("\"by\":\"self\"");
    }

    [Fact]
    public async Task People_who_own_guides_cannot_delete_their_account_until_the_guides_are_someone_elses()
    {
        var profile = await _ed.OpenAsync("/Account/Profile");
        profile.QuerySelector("#erasure-blockers")!.TextContent.Should().Contain("They own 1 guide").And.Contain("They own 1 page (in the trash too)");
        profile.QuerySelector("#delete-account-form").Should().BeNull();

        await using var scope = _factory.Services.CreateAsyncScope();
        var refused = await PersonalDataCommands.EraseAsync(_factory.Services, Ed, confirmed: true, TextWriter.Null);
        refused.Should().Be(PersonalDataCommands.Refused);
        (await PersonalDataCommands.EraseAsync(_factory.Services, Ed, confirmed: false, TextWriter.Null)).Should().Be(PersonalDataCommands.Usage, "--yes is required");
    }

    [Fact]
    public async Task The_owner_erases_a_member_who_was_deactivated_and_whose_guides_went_to_someone_else()
    {
        var lea = await _factory.AddMemberAsync(_acme, Lea, WorkspaceRole.Editor);
        await _factory.CreateGuideAsync(Lea, "Lea's checklist");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<MemberDeactivationService>().DeactivateAsync(_acme, _oliveId, lea, _oliveId, Ct)).Succeeded.Should().BeTrue();
        }

        var members = await _olive.OpenAsync("/w/acme/members");
        members.QuerySelector("#deactivated-members details.erase-member").Should().NotBeNull("owners can erase a deactivated member's data");
        var erased = await _olive.PostAsync("/w/acme/members?handler=Erase", new Dictionary<string, string?> { ["userId"] = lea.ToString(), ["confirmEmail"] = Lea });
        TestBrowser.IsRedirect(erased.StatusCode).Should().BeTrue();
        (await Users<NabuUser>(db => db.Users.SingleAsync(u => u.Id == lea, Ct))).ErasedUtc.Should().NotBeNull();
        (await Users<Nabu.Core.Guides.Guide>(db => db.Guides.SingleAsync(g => g.Title == "Lea's checklist", Ct))).OwnerId.Should().Be(_oliveId, "the guide went to Olive when Lea was deactivated");
        (await _olive.OpenAsync("/w/acme/members")).QuerySelector("#deactivated-members").Should().BeNull("an erased person is no longer a member at all");
    }

    private Task<T> Users<T>(Func<Nabu.Infrastructure.Data.NabuDbContext, Task<T>> query) => GuideData.QueryAsync(_factory, query);

    private async Task<TestBrowser> SignInAsync(string email)
    {
        var browser = new TestBrowser(_factory);
        TestBrowser.IsRedirect((await browser.SignInAsync(email)).StatusCode).Should().BeTrue();
        await browser.OpenAsync("/");
        return browser;
    }
}
