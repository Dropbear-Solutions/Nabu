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
using Nabu.IntegrationTests.Workspaces;
using Nabu.Web.Accounts;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>
/// ADM-09 (ADR 0044): people download their own data, and so do the Owners and Admins of the only workspace they belong
/// to, and the server's operator; the audit log names who downloaded it. Their data is erased by themselves, by the
/// Owner of the workspace they were deactivated in (or are deactivated in, in the same step), or by the server's
/// operator. Erasure anonymises the account (which stays, as guides, comments and the audit log refer to it), deletes
/// what is only theirs and the personal data of their audit entries, keeps their comments under "Deleted user #id",
/// and turns mentions of them into plain text; it refuses while they own guides.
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
        _factory.ServiceOverrides.Add(services => services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, TestClientAddress>());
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
        data.GetProperty("signedInExtensions").ValueKind.Should().Be(JsonValueKind.Array, "SEC-12: the extensions' sign-ins, with their browser and address");
        data.GetProperty("auditEntries").EnumerateArray().Should().Contain(e => e.GetProperty("action").GetString() == "user.signed_in");

        data.GetProperty("recordings").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).Should().Equal(recording);
        var usage = data.GetProperty("aiUsage").EnumerateArray().Should().ContainSingle().Subject;
        (usage.GetProperty("feature").GetString(), usage.GetProperty("model").GetString(), usage.GetProperty("inputTokens").GetInt64()).Should().Be(("StepText", "llama3.2", 120L));
        var suggestion = data.GetProperty("aiSuggestions").EnumerateArray().Should().ContainSingle().Subject;
        (suggestion.GetProperty("id").GetGuid(), suggestion.GetProperty("askedForIt").GetBoolean()).Should().Be((suggestionId, true));
        suggestion.TryGetProperty("after", out _).Should().BeFalse("the suggested text belongs to the guide, not to the person");

        await _factory.RunJobsAsync();
        (await _factory.EventsAsync("user.data_exported")).Should().ContainSingle().Which.Should().Contain(_edId.ToString());

        (await _factory.AuditAsync(_edId)).Where(a => a.Action == "user.data_exported").Select(a => (a.ActorUserId, a.Details["by"]))
            .Should().Equal([(_edId, "self")], "the entry names who downloaded the data");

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
        (await _factory.AuditAsync(_edId)).Where(a => a.Action == "user.data_exported").Select(a => (a.ActorUserId, a.Details["by"]))
            .Should().Equal([(_edId, "self"), (null, "operator"), (null, "operator")]);
    }

    [Fact]
    public async Task What_others_did_to_someone_is_in_their_data_apart_and_without_naming_who_ADM_09()
    {
        // ADR 0084: Olive changes Ed's role, signs him out everywhere and deactivates him, giving his content to herself;
        // a sign-in on his account is refused with nobody acting.
        const string oliveAddress = "198.51.100.77";
        _olive.Client.DefaultRequestHeaders.Add(TestClientAddress.Header, oliveAddress);
        (await _olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/workspace/members/{_edId}/role", new { role = "Viewer" })).IsSuccessStatusCode.Should().BeTrue();
        (await _olive.SendJsonAsync(HttpMethod.Post, $"/api/v1/workspace/members/{_edId}/sign-out")).IsSuccessStatusCode.Should().BeTrue();
        (await _olive.SendJsonAsync(HttpMethod.Post, $"/api/v1/workspace/members/{_edId}/deactivate", new { receiverId = _oliveId })).IsSuccessStatusCode.Should().BeTrue();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<Nabu.Core.Events.IDomainEvents>()
                .PublishAsync(new Nabu.Core.Events.UserSignInFailed(_edId, "microsoft", Nabu.Core.Events.UserSignInFailed.Refused), Ct);
        }

        await _factory.RunJobsAsync();
        using var written = new MemoryStream();
        (await PersonalDataCommands.ExportAsync(_factory.Services, Ed, file: null, written, TextWriter.Null)).Should().Be(PersonalDataCommands.Done);
        var data = PersonalDataExport.Json(written.ToArray()).RootElement;

        var about = data.GetProperty("auditEntriesAboutThem").EnumerateArray().ToList();
        var byAdmin = about.Where(e => e.GetProperty("by").GetString() == "workspace_admin").ToList();
        byAdmin.Select(e => e.GetProperty("action").GetString()).Should().Contain(["member.role_changed", "member.signed_out", "member.deactivated"]);
        byAdmin.Should().OnlyContain(e => e.GetProperty("workspace").GetString() == "Acme" && e.GetProperty("workspaceId").GetGuid() == _acme);
        byAdmin.Where(e => e.TryGetProperty("address", out _) || e.TryGetProperty("browser", out _)).Should().BeEmpty("the admin's address and browser are theirs");
        using var roleChange = JsonDocument.Parse(byAdmin.First(e => e.GetProperty("action").GetString() == "member.role_changed").GetProperty("details").GetString()!);
        (roleChange.RootElement.GetProperty("previousRole").GetString(), roleChange.RootElement.GetProperty("role").GetString()).Should().Be(("Editor", "Viewer"));
        using var deactivated = JsonDocument.Parse(byAdmin.Single(e => e.GetProperty("action").GetString() == "member.deactivated").GetProperty("details").GetString()!);
        deactivated.RootElement.GetProperty("role").GetString().Should().Be("Viewer");
        deactivated.RootElement.TryGetProperty("receiverUserId", out _).Should().BeFalse("who received his content is someone else's data");
        about.Should().ContainSingle(e => e.GetProperty("action").GetString() == "user.sign_in_failed" && e.GetProperty("by").GetString() == "nabu");

        var aboutText = string.Join("\n", about.Select(e => e.GetRawText()));
        aboutText.Should().NotContain(_oliveId.ToString()).And.NotContain("owner@example.com").And.NotContain(oliveAddress);
        data.GetRawText().Should().NotContain(oliveAddress, "no address of the admin's is anywhere in his data");
        data.GetProperty("auditEntries").EnumerateArray().Select(e => e.GetProperty("action").GetString())
            .Should().NotContain(["member.role_changed", "member.signed_out", "member.deactivated"], "what he did is listed apart from what was done to him");
    }

    [Fact]
    public async Task Owners_and_admins_download_the_data_of_a_member_of_this_workspace_only_and_the_log_names_them_ADM_09()
    {
        var adaId = await _factory.AddMemberAsync(_acme, "ada@example.com", WorkspaceRole.Admin);
        using var ada = await SignInAsync("ada@example.com");
        (await _ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{_guide.Id}/comments", new { body = "Remember the paper size." })).StatusCode.Should().Be(HttpStatusCode.Created);

        var members = await ada.OpenAsync("/w/acme/members");
        members.QuerySelectorAll("a.member-data").Select(a => a.GetAttribute("href")).Should().Contain(h => h!.Contains(_edId.ToString()))
            .And.NotContain(h => h!.Contains(_oliveId.ToString()), "an Admin manages no Owner");

        var response = await ada.GetAsync($"/w/acme/members?handler=DownloadData&userId={_edId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        response.Content.Headers.ContentDisposition!.FileName!.Trim('"').Should().StartWith("nabu-member-data-");
        using (var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(Ct))))
        {
            var data = JsonDocument.Parse(await ReadAsync(zip.GetEntry(PersonalDataService.DataFileName)!)).RootElement;
            data.GetProperty("profile").GetProperty("email").GetString().Should().Be(Ed);
            data.GetProperty("comments").EnumerateArray().Select(c => c.GetProperty("text").GetString()).Should().Equal("Remember the paper size.");
        }

        var exported = (await _factory.AuditAsync(_edId)).Should().ContainSingle(a => a.Action == "user.data_exported").Subject;
        (exported.ActorUserId, exported.WorkspaceId, exported.Details["by"]).Should().Be((adaId, _acme, "workspace_admin"));

        // Not an Owner's data for an Admin; and not the data of someone who belongs to another workspace too, which
        // covers that workspace as well: the server's operator downloads that.
        TestBrowser.IsRedirect((await ada.GetAsync($"/w/acme/members?handler=DownloadData&userId={_oliveId}")).StatusCode).Should().BeTrue();
        await _factory.CreateOwnerOfNewWorkspaceAsync("mallory@globex.example", "Globex");
        var globex = await _factory.WorkspaceIdAsync("Globex");
        await GuideData.ExecuteAsync(_factory, db =>
        {
            db.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = globex, UserId = _vicId, Role = WorkspaceRole.Viewer, JoinedUtc = DateTime.UtcNow });
            return Task.CompletedTask;
        });
        TestBrowser.IsRedirect((await _olive.GetAsync($"/w/acme/members?handler=DownloadData&userId={_vicId}")).StatusCode).Should().BeTrue();
        (await _factory.AuditAsync(_oliveId)).Should().NotContain(a => a.Action == "user.data_exported");
        (await _factory.AuditAsync(_vicId)).Should().NotContain(a => a.Action == "user.data_exported");
        (await _vic.GetAsync($"/w/acme/members?handler=DownloadData&userId={_edId}")).StatusCode.Should().NotBe(HttpStatusCode.OK, "only Owners and Admins open the members page");
    }

    [Fact]
    public async Task An_owner_deactivates_a_member_and_erases_their_data_in_one_go_and_their_comments_stay_ADM_09()
    {
        var comment = await (await _ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{_guide.Id}/comments", new { body = "Remember the paper size." })).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var threadId = comment.GetProperty("comment").GetProperty("id").GetGuid();
        var form = new Dictionary<string, string?> { ["userId"] = _edId.ToString(), ["receiverId"] = _oliveId.ToString(), ["erase"] = "true", ["confirmEmail"] = "someone-else@example.com" };

        // An Admin may deactivate, but not erase; a wrong email confirms nothing. Neither does anything.
        await _factory.AddMemberAsync(_acme, "ada@example.com", WorkspaceRole.Admin);
        using var ada = await SignInAsync("ada@example.com");
        (await ada.OpenAsync("/w/acme/members")).QuerySelector("#deactivate-erase").Should().BeNull("only Owners erase");
        TestBrowser.IsRedirect((await ada.PostAsync("/w/acme/members?handler=Deactivate", new Dictionary<string, string?>(form) { ["confirmEmail"] = Ed })).StatusCode).Should().BeTrue();
        (await _olive.OpenAsync("/w/acme/members")).QuerySelector("#deactivate-erase").Should().NotBeNull();
        TestBrowser.IsRedirect((await _olive.PostAsync("/w/acme/members?handler=Deactivate", form)).StatusCode).Should().BeTrue();
        (await Users(db => db.WorkspaceMembers.AnyAsync(m => m.UserId == _edId && m.WorkspaceId == _acme, Ct))).Should().BeTrue("Ed is still an active member");
        (await Users<NabuUser>(db => db.Users.SingleAsync(u => u.Id == _edId, Ct))).ErasedUtc.Should().BeNull();

        await _olive.OpenAsync("/w/acme/members");
        var done = await _olive.PostAsync("/w/acme/members?handler=Deactivate", new Dictionary<string, string?>(form) { ["confirmEmail"] = Ed });
        TestBrowser.IsRedirect(done.StatusCode).Should().BeTrue();

        // His guide and page went to Olive first, then his data was erased.
        var user = await Users<NabuUser>(db => db.Users.SingleAsync(u => u.Id == _edId, Ct));
        user.ErasedUtc.Should().NotBeNull();
        user.DisplayName.Should().Be(PersonalDataService.ErasedName(_edId));
        (await Users<Nabu.Core.Guides.Guide>(db => db.Guides.SingleAsync(g => g.Id == _guide.Id, Ct))).OwnerId.Should().Be(_oliveId);
        (await Users(db => db.Pages.Where(p => p.Id == _edsPage).Select(p => p.OwnerId).SingleAsync(Ct))).Should().Be(_oliveId);
        (await Users(db => db.WorkspaceMembers.IgnoreQueryFilters().AnyAsync(m => m.UserId == _edId, Ct))).Should().BeFalse();

        // His comment stays, as he wrote it, under "Deleted user #id".
        var kept = await Users<Comment>(db => db.Comments.SingleAsync(c => c.Id == threadId, Ct));
        (kept.Body, kept.DeletedUtc).Should().Be(("Remember the paper size.", (DateTime?)null));
        var threads = (await (await _olive.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{_guide.Id}/comments")).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("threads");
        var first = threads.EnumerateArray().Single(t => t.GetProperty("first").GetProperty("id").GetGuid() == threadId).GetProperty("first");
        first.GetProperty("author").GetProperty("displayName").GetString().Should().Be("Deleted user #" + _edId.ToString("N")[..8]);
        first.GetProperty("html").GetString().Should().Contain("Remember the paper size.");

        var audit = await _factory.AuditAsync(_edId);
        audit.Should().Contain(a => a.Action == "member.deactivated" && a.ActorUserId == _oliveId);
        var erased = audit.Should().ContainSingle(a => a.Action == "user.erased").Subject;
        (erased.ActorUserId, erased.Details["by"]).Should().Be((_oliveId, "workspace_owner"));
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
        var kept = await Users<Comment>(db => db.Comments.SingleAsync(c => c.Id == threadId, Ct));
        (kept.Body, kept.DeletedUtc).Should().Be(("Which supplier?", (DateTime?)null), "ADM-09: their comments stay, under the account's new name");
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
