using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Comments;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Library;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Pages;
using Nabu.Web.Configuration;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// EXP-08 (ADR 0051, C15): a workspace written to a workspace file and imported again arrives intact (the v0.5
/// acceptance check: members and roles, teams, tags, folders and their Restricted boundaries, grants, guides with their
/// screenshots, layers and kept originals, comments with their mentions, and pages with their blocks and files (ADR 0059)),
/// the trash stays behind, people are
/// matched by verified email address, an import into an existing workspace lands in a Restricted folder, and a file
/// written by anyone else is checked as untrusted input.
/// </summary>
public sealed class WorkspaceTransferTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Olive = "owner@example.com";
    private const string Ed = "ed@example.com";
    private const string Vic = "vic@example.com";
    private const string Ray = "ray@example.com";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nabu-workspace-files-" + Guid.NewGuid().ToString("N"));
    private NabuAppFactory _factory = null!;
    private TestBrowser _olive = null!;
    private Guid _acme;
    private Guid _oliveId;
    private Guid _edId;
    private Guid _vicId;
    private Guid _rayId;
    private SeededGuide _invoice = null!;
    private Page? _raysPage;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        _olive = new TestBrowser(_factory);
        await _olive.SetupOwnerAsync(_factory);
        _acme = await _factory.WorkspaceIdAsync("Acme");
        _oliveId = await _factory.UserIdAsync(Olive);
        _edId = await _factory.AddMemberAsync(_acme, Ed, WorkspaceRole.Editor);
        _vicId = await _factory.AddMemberAsync(_acme, Vic, WorkspaceRole.Viewer);
        _rayId = await _factory.AddMemberAsync(_acme, Ray, WorkspaceRole.Editor);
        await SeedAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _olive.Dispose();
        await _factory.DisposeAsync();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_workspace_export_imports_into_a_new_workspace_intact()
    {
        var file = await ExportAsync();
        using (var zip = ZipFile.OpenRead(file))
        {
            zip.Entries.Select(e => e.FullName).Should().Contain(["workspace.json", "guides/00001.json", "guides/00004.json", "pages/00001.json", "pages/00002.json"])
                .And.NotContain("guides/00005.json", "the trashed guide stays behind").And.NotContain("pages/00003.json", "so does the trashed page");
            using var manifest = JsonDocument.Parse(zip.GetEntry("workspace.json")!.Open());
            manifest.RootElement.GetProperty("format").GetString().Should().Be("nabu.workspace");
            manifest.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(2);
            manifest.RootElement.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("email").GetString()).Should().Contain([Olive, Ed, Vic, Ray]);
        }

        using var output = new StringWriter();
        (await WorkspaceCommands.ImportAsync(_factory.Services, ["workspace", "import", file, "--owner", Olive, "--name", "Acme copy"], output))
            .Should().Be(WorkspaceCommands.Done, output.ToString());
        output.ToString().Should().Contain("/w/acme-copy").And.NotContain("no account here")
            .And.Contain("2 pages").And.Contain("\"Invoice handbook\": 1 blocks were left out");
        var copy = await _factory.WorkspaceIdAsync("Acme copy");

        // The settings, among them the sites that may show guides (SHR-06) and the look of exports (BRD-02).
        var settings = await Query(db => db.Workspaces.Where(w => w.Id == copy).Select(w => new { w.BrandColour, w.ExportFooter, w.EmbedOrigins, w.ShowNabuCredit }).SingleAsync(Ct));
        (settings.BrandColour, settings.ExportFooter, settings.EmbedOrigins).Should().Be(("#8a2be2", "Acme Ltd. For internal use only.", "https://intranet.example.com\nhttps://*.example.org"));
        settings.ShowNabuCredit.Should().BeFalse("BRD-04's choice travels with the workspace (ADR 0066)");

        // Members and roles, teams and tags.
        (await Query(db => db.WorkspaceMembers.IgnoreQueryFilters().Where(m => m.WorkspaceId == copy).ToDictionaryAsync(m => m.UserId, m => m.Role, Ct)))
            .Should().BeEquivalentTo(new Dictionary<Guid, WorkspaceRole> { [_oliveId] = WorkspaceRole.Owner, [_edId] = WorkspaceRole.Editor, [_vicId] = WorkspaceRole.Viewer, [_rayId] = WorkspaceRole.Editor });
        var team = await Query(db => db.Teams.SingleAsync(t => t.WorkspaceId == copy, Ct));
        team.Name.Should().Be("Support");
        (await Query(db => db.TeamMembers.Where(m => m.TeamId == team.Id).Select(m => m.UserId).ToListAsync(Ct))).Should().Equal(_edId);
        var tag = await Query(db => db.Tags.SingleAsync(t => t.WorkspaceId == copy, Ct));
        (tag.Name, tag.Colour).Should().Be(("Billing", "blue"));

        // Folders keep their tree, Restricted boundaries and grants; personal spaces stay personal.
        var folders = await Query(db => db.Folders.Where(f => f.WorkspaceId == copy).ToListAsync(Ct));
        var finance = folders.Single(f => f.Name == "Finance");
        var invoices = folders.Single(f => f.Name == "Invoices");
        (finance.IsRestricted, finance.BoundaryPath).Should().Be((true, finance.Path));
        (invoices.ParentId, invoices.Path, invoices.BoundaryPath).Should().Be((finance.Id, finance.Path + Folder.Segment(invoices.Id) + "/", finance.Path));
        folders.Single(f => f.Name == "Handbook").IsRestricted.Should().BeFalse();
        folders.Where(f => f.Kind == FolderKind.Personal).Select(f => f.OwnerUserId).Should().BeEquivalentTo(new Guid?[] { _oliveId, _edId, _rayId });
        (await Query(db => db.Grants.Where(g => g.ItemId == finance.Id).Select(g => new { g.PrincipalType, g.PrincipalId, g.Level }).ToListAsync(Ct)))
            .Should().BeEquivalentTo([new { PrincipalType = PrincipalType.Team, PrincipalId = team.Id, Level = AccessLevel.Edit }, new { PrincipalType = PrincipalType.User, PrincipalId = _vicId, Level = AccessLevel.View }]);
        (await Query(db => db.ItemTags.Where(t => t.TagId == tag.Id).Select(t => t.ItemType).ToListAsync(Ct))).Should().BeEquivalentTo([ItemType.Folder, ItemType.Guide]);

        // Guides, with their steps, screenshots, layers and kept originals; the trash stays behind.
        var guides = await Query(db => db.Guides.Where(g => g.WorkspaceId == copy).ToListAsync(Ct));
        guides.Select(g => g.Title).Should().BeEquivalentTo(["Paying an invoice", "Ed's draft", "Ray's notes", "Welcome"]);
        var invoice = guides.Single(g => g.Title == "Paying an invoice");
        (invoice.OwnerId, invoice.FolderId, invoice.SourceDomain).Should().Be((_edId, invoices.Id, "expenses.example.com"));
        invoice.Language.Should().Be("fr-FR", "L10N-03: a guide keeps its language");
        var source = await Query(db => db.Steps.Where(s => s.GuideId == _invoice.Id).OrderBy(s => s.SortOrder).ToListAsync(Ct));
        var steps = await Query(db => db.Steps.Where(s => s.GuideId == invoice.Id).OrderBy(s => s.SortOrder).ToListAsync(Ct));
        steps.Select(s => (s.Kind, s.CalloutStyle, s.ActionType, s.InstructionHtml, s.PageUrl, s.ImageWidth, s.ImageHeight, s.ViewJson))
            .Should().Equal(source.Select(s => (s.Kind, s.CalloutStyle, s.ActionType, s.InstructionHtml, s.PageUrl, s.ImageWidth, s.ImageHeight, s.ViewJson)));
        steps.Should().Contain(s => s.Kind == StepKind.Callout && s.CalloutStyle == CalloutStyle.Warning, "EDT-07: callouts travel with their style");
        var shot = steps.Single(s => s.ImageBlobKey is not null);
        StepView.Parse(shot.ViewJson).Blurs.Should().ContainSingle("the blur stays a layer, editable as before");
        shot.OriginalBlobKey.Should().NotBeNull("Owners and Admins keep the original under the workspace's policy");
        var blobs = _factory.Services.GetRequiredService<IBlobStore>();
        (await blobs.ExistsAsync(shot.ImageBlobKey!, Ct)).Should().BeTrue();
        (await blobs.ExistsAsync(shot.OriginalBlobKey!, Ct)).Should().BeTrue();

        // Comments, threads and mentions.
        var comments = await Query(db => db.Comments.Where(c => c.ItemId == invoice.Id).OrderBy(c => c.CreatedUtc).ToListAsync(Ct));
        comments.Should().HaveCount(3);
        var question = comments.Single(c => c.ThreadId == null && c.AuthorId == _vicId);
        (question.StepId, question.ResolvedById).Should().Be((shot.Id, _edId));
        var reply = comments.Single(c => c.ThreadId == question.Id);
        (reply.AuthorId, reply.Body).Should().Be((_edId, "The usual one, " + MarkdownLite.Mention(_vicId, "vic")));
        (await Query(db => db.CommentMentions.Where(m => m.CommentId == reply.Id).Select(m => m.UserId).ToListAsync(Ct))).Should().Equal(_vicId);

        // Access is as it was: Vic sees the Finance guides through his grant and the Handbook as a member, not Ed's draft.
        (await LevelAsync(_vicId, invoice.Id)).Should().Be(AccessLevel.View);
        (await LevelAsync(_vicId, guides.Single(g => g.Title == "Welcome").Id)).Should().Be(AccessLevel.View);
        (await LevelAsync(_vicId, guides.Single(g => g.Title == "Ed's draft").Id)).Should().Be(AccessLevel.None);
        (await LevelAsync(_edId, invoice.Id)).Should().Be(AccessLevel.Manage);
        (await _olive.OpenAsync($"/guides/{invoice.Id}")).QuerySelector("img.step-image").Should().NotBeNull("the screenshot shows in the new workspace");

        // PAG-01 and PAG-02: pages with their blocks and files; a block showing a guide that stayed behind is left out.
        var pages = await Query(db => db.Pages.Where(p => p.WorkspaceId == copy).ToListAsync(Ct));
        pages.Select(p => p.Title).Should().BeEquivalentTo(["Invoice handbook", "Ray's page"]);
        var handbookPage = pages.Single(p => p.Title == "Invoice handbook");
        (handbookPage.OwnerId, handbookPage.FolderId).Should().Be((_edId, invoices.Id));
        handbookPage.Language.Should().Be("de", "L10N-03: so does a page");
        var blocks = await Query(db => db.PageBlocks.Where(b => b.PageId == handbookPage.Id).OrderBy(b => b.SortOrder).ToListAsync(Ct));
        blocks.Select(b => b.Kind).Should().Equal(PageBlockKind.Heading, PageBlockKind.Text, PageBlockKind.Guide, PageBlockKind.Video, PageBlockKind.Image, PageBlockKind.File, PageBlockKind.Video, PageBlockKind.Callout, PageBlockKind.Divider);
        (blocks[0].Text, blocks[0].Level, blocks[1].Html).Should().Be(("Before you pay", 2, "<p>Check the <strong>order</strong>.</p>"));
        (blocks[7].CalloutStyle, blocks[7].Html, blocks[7].Text).Should().Be((CalloutStyle.Warning, "<p>Never pay <strong>twice</strong>.</p>", "Never pay twice."));
        (blocks[8].CalloutStyle, blocks[8].Html).Should().Be(((CalloutStyle?)null, string.Empty));
        blocks[2].GuideId.Should().Be(invoice.Id, "the page shows the imported guide");
        (blocks[3].VideoProvider, blocks[3].VideoId, blocks[3].Text).Should().Be((VideoProvider.YouTube, "dQw4w9WgXcQ", "The whole process"));
        (blocks[4].Width, blocks[4].Height, blocks[4].Text).Should().Be((64, 48, "The invoice form"));
        (blocks[5].FileName, blocks[5].FileSize, blocks[5].Text).Should().Be(("policy.txt", 11L, "The policy"));
        (blocks[6].VideoProvider, blocks[6].FileSize).Should().Be((VideoProvider.Upload, (long)PageApi.Mp4.Length));
        foreach (var key in blocks.Select(b => b.FileKey).OfType<string>())
        {
            (await blobs.ExistsAsync(key, Ct)).Should().BeTrue(key);
        }

        (await PageLevelAsync(_vicId, handbookPage.Id)).Should().Be(AccessLevel.View, "Vic's grant on Finance covers its pages");

        await _factory.RunJobsAsync();
        (await _factory.EventsAsync("export.workspace")).Should().ContainSingle().Which.Should().Contain("\"guides\":4");
        (await _factory.EventsAsync("import.workspace")).Should().ContainSingle().Which.Should().Contain(copy.ToString());
        (await _factory.EventsAsync("member.joined")).Count(e => e.Contains("\"via\":\"import\"")).Should().Be(3);
    }

    [Fact]
    public async Task Imported_into_an_existing_workspace_everything_lands_in_a_Restricted_folder_and_people_not_found_are_reported()
    {
        var file = await ExportAsync();

        // Ray's address differs on this server, so nobody matches the Ray of the file.
        await GuideData.ExecuteAsync(_factory, db => db.Users.Where(u => u.Id == _rayId).ExecuteUpdateAsync(
            s => s.SetProperty(u => u.Email, "ray@elsewhere.example").SetProperty(u => u.NormalizedEmail, "RAY@ELSEWHERE.EXAMPLE"), Ct));

        using var output = new StringWriter();
        (await WorkspaceCommands.ImportAsync(_factory.Services, ["workspace", "import", file, "--owner", Olive, "--into", "acme"], output))
            .Should().Be(WorkspaceCommands.Done, output.ToString());
        output.ToString().Should().Contain("Restricted folder").And.Contain("ray <ray@example.com>: 1 guides and 1 pages reassigned, 1 grants left out, 1 comments");

        var wrapper = await Query(db => db.Folders.SingleAsync(f => f.WorkspaceId == _acme && f.Name == "Imported from Acme", Ct));
        (wrapper.ParentId, wrapper.IsRestricted).Should().Be((null, true));
        var imported = await Query(db => db.Folders.Where(f => f.ParentId == wrapper.Id).ToListAsync(Ct));
        imported.Select(f => f.Name).Should().BeEquivalentTo(["Finance", "Handbook", "Olive Owner's personal space", "ed's personal space", "ray's personal space"]);
        imported.Should().OnlyContain(f => f.Kind == FolderKind.Shared, "only the person's own personal space can be personal");

        var guides = await Query(db => (from g in db.Guides
                                        join f in db.Folders on g.FolderId equals f.Id
                                        where g.WorkspaceId == _acme && f.Path.StartsWith(wrapper.Path)
                                        select g).ToListAsync(Ct));
        guides.Should().HaveCount(4);
        guides.Single(g => g.Title == "Ray's notes").OwnerId.Should().Be(_oliveId, "Ray has no account here");
        var edsDraft = guides.Single(g => g.Title == "Ed's draft");
        edsDraft.OwnerId.Should().Be(_edId);
        (await LevelAsync(_edId, edsDraft.Id)).Should().Be(AccessLevel.Manage, "Ed keeps his own guides");
        (await LevelAsync(_vicId, guides.Single(g => g.Title == "Paying an invoice").Id)).Should().Be(AccessLevel.View, "a grant inside a Restricted folder still counts");
        (await LevelAsync(_vicId, guides.Single(g => g.Title == "Welcome").Id)).Should().Be(AccessLevel.None, "what everyone saw there waits for an Admin to share it here");

        (await Query(db => db.Teams.Where(t => t.WorkspaceId == _acme).Select(t => t.Name).ToListAsync(Ct))).Should().BeEquivalentTo(["Support", "Support (2)"]);
        (await Query(db => db.Tags.CountAsync(t => t.WorkspaceId == _acme, Ct))).Should().Be(1, "the tag of the same name is used");
        (await Query(db => db.Pages.SingleAsync(p => p.WorkspaceId == _acme && p.Title == "Ray's page" && p.FolderId != _raysPage!.FolderId, Ct))).OwnerId.Should().Be(_oliveId, "Ray has no account here");
        var raysComment = await Query(db => db.Comments.SingleAsync(c => c.WorkspaceId == _acme && c.Body.EndsWith("Ray was here.") && c.CreatedUtc != default && c.ItemId != _invoice.Id, Ct));
        (raysComment.AuthorId, raysComment.Body).Should().Be((_oliveId, "**ray:** Ray was here."));
    }

    [Fact]
    public async Task A_file_from_anywhere_is_checked_as_untrusted_input()
    {
        var file = Path.Combine(_folder, "outside.nabu-workspace.zip");
        var mallory = Guid.NewGuid();
        var folder = Guid.NewGuid();
        var guideInFile = Guid.NewGuid();
        var at = "2026-01-01T00:00:00Z";
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            Write(zip, "workspace.json", $$$"""
                {"format":"nabu.workspace","schemaVersion":2,"generator":"elsewhere","exportedUtc":"{{{at}}}",
                 "workspace":{"id":"{{{Guid.NewGuid()}}}","name":"Outside","createdUtc":"{{{at}}}","settings":{"originalsPolicy":"keepNone",
                  "brandColour":"red;}body{display:none","exportFooter":"{{{new string('x', 201)}}}","embedSites":["https://ok.example.com","javascript:alert(1)"]} },
                 "people":[{"id":"{{{mallory}}}","name":"Mallory","email":"mallory@example.com"}],
                 "members":[{"person":"{{{mallory}}}","role":"owner","joinedUtc":"{{{at}}}"}],
                 "folders":[{"id":"{{{folder}}}","name":"Docs\u0000","createdUtc":"{{{at}}}"}],
                 "guides":["guides/00001.json","guides/00002.json"],
                 "pages":["pages/00001.json"]}
                """);
            Write(zip, "pages/00001.json", $$$"""
                {"id":"{{{Guid.NewGuid()}}}","folder":"{{{folder}}}","owner":"{{{mallory}}}","title":"Page\u0000 one","createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}",
                 "blocks":[
                  {"id":"{{{Guid.NewGuid()}}}","kind":"heading","text":"   ","createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","kind":"heading","text":"Intro","level":7,"createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","kind":"text","html":"<script>alert(1)</script><p>Fine</p>","createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","kind":"guide","guide":"{{{guideInFile}}}","createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","kind":"guide","guide":"{{{Guid.NewGuid()}}}","createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","kind":"video","videoProvider":"youTube","videoId":"x\" onload=\"alert(1)","createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","kind":"video","videoProvider":"upload","file":"files/a.png","createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","kind":"image","file":"files/../../etc/passwd","createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","kind":"file","file":"files/a.png","fileName":"../../run.sh","createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"}]}
                """);
            Write(zip, "guides/00001.json", $$$"""
                {"id":"{{{guideInFile}}}","folder":"{{{folder}}}","owner":"{{{mallory}}}","title":"Hello","createdUtc":"{{{at}}}","updatedUtc":"2999-01-01T00:00:00Z",
                 "descriptionHtml":"<script>alert(1)</script><p>Fine</p>",
                 "steps":[
                  {"id":"{{{Guid.NewGuid()}}}","instructionHtml":"<img src=x onerror=alert(1)>One","image":{"path":"files/a.png","width":10,"height":10},"view":{"blurs":"everything"},"createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","instructionHtml":"<p>Two</p>","image":{"path":"files/../../etc/passwd","width":1,"height":1},"createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"},
                  {"id":"{{{Guid.NewGuid()}}}","instructionHtml":"<p>Three</p>","pageUrl":"javascript:alert(1)","image":{"path":"files/a.png","width":99,"height":99},"createdUtc":"{{{at}}}","updatedUtc":"{{{at}}}"}],
                 "comments":[{"id":"{{{Guid.NewGuid()}}}","author":"{{{mallory}}}","body":"Ask @[Mallory](user:{{{mallory}}})","createdUtc":"{{{at}}}"}]}
                """);
            var png = zip.CreateEntry("files/a.png");
            await using (var stream = png.Open())
            {
                await stream.WriteAsync(TestImages.Png(40, 30), Ct);
            }
        }

        using var output = new StringWriter();
        (await WorkspaceCommands.ImportAsync(_factory.Services, ["workspace", "import", file, "--owner", Olive], output)).Should().Be(WorkspaceCommands.Done, output.ToString());
        output.ToString().Should().Contain("Mallory <mallory@example.com>: 1 guides and 1 pages reassigned")
            .And.Contain("\"Page one\": 2 blocks were left out")
            .And.Contain("2 files on pages were missing, too large or not of their kind")
            .And.Contain("layers could not be read")
            .And.Contain("guides/00002.json is listed but not in the file");

        var outside = await _factory.WorkspaceIdAsync("Outside");
        (await Query(db => db.Workspaces.Where(w => w.Id == outside).Select(w => new { w.BrandColour, w.ExportFooter, w.EmbedOrigins }).SingleAsync(Ct)))
            .Should().BeEquivalentTo(new { BrandColour = (string?)null, ExportFooter = (string?)null, EmbedOrigins = (string?)null }, "settings are checked as the settings page checks them");
        (await Query(db => db.WorkspaceMembers.Where(m => m.WorkspaceId == outside).Select(m => m.UserId).ToListAsync(Ct))).Should().Equal(_oliveId);
        (await Query(db => db.Folders.SingleAsync(f => f.WorkspaceId == outside, Ct))).Name.Should().Be("Docs");
        var guide = await Query(db => db.Guides.SingleAsync(g => g.WorkspaceId == outside, Ct));
        (guide.OwnerId, guide.DescriptionHtml).Should().Be((_oliveId, "<p>Fine</p>"));
        guide.UpdatedUtc.Should().BeBefore(DateTime.UtcNow.AddMinutes(1), "a time in the future is now");
        var steps = await Query(db => db.Steps.Where(s => s.GuideId == guide.Id).OrderBy(s => s.SortOrder).ToListAsync(Ct));
        steps[0].ImageBlobKey.Should().BeNull("a screenshot whose layers cannot be read could show what they blurred");
        steps[0].InstructionHtml.Should().NotContain("onerror");
        steps[1].ImageBlobKey.Should().BeNull("only the files the archive names under files/ are read");
        steps[2].ImageBlobKey.Should().StartWith(BlobKeys.ContentFolder + "/").And.EndWith(".webp", "every image is decoded and encoded again");
        (steps[2].ImageWidth, steps[2].ImageHeight, steps[2].PageUrl).Should().Be((40, 30, null));
        (await Query(db => db.Comments.SingleAsync(c => c.ItemId == guide.Id, Ct))).Body.Should().Be("**Mallory:** Ask @Mallory", "a mention of someone not here is plain text");

        // PAG-01 and PAG-02: a page's blocks are checked as the editor checks them.
        var page = await Query(db => db.Pages.SingleAsync(p => p.WorkspaceId == outside, Ct));
        (page.Title, page.OwnerId).Should().Be(("Page one", _oliveId));
        var blocks = await Query(db => db.PageBlocks.Where(b => b.PageId == page.Id).OrderBy(b => b.SortOrder).ToListAsync(Ct));
        blocks.Select(b => b.Kind).Should().Equal(PageBlockKind.Heading, PageBlockKind.Text, PageBlockKind.Guide, PageBlockKind.Video, PageBlockKind.Video, PageBlockKind.Image, PageBlockKind.File);
        (blocks[0].Text, blocks[0].Level).Should().Be(("Intro", 2));
        blocks[1].Html.Should().Be("<p>Fine</p>");
        blocks[2].GuideId.Should().Be(guide.Id, "the guide of the file, under its new ID");
        blocks[3].Should().Match<PageBlock>(b => b.VideoProvider == null && b.VideoId == null && b.FileKey == null, "an ID that is not YouTube's is not kept");
        blocks[4].FileKey.Should().BeNull("a video must be an MP4");
        blocks[5].FileKey.Should().BeNull("only the files the archive names under files/ are read");
        (blocks[6].FileName, blocks[6].FileKey).Should().Match<(string?, string?)>(f => f.Item1 == "run.sh" && f.Item2 != null);

        // Files that are not workspace files, or are from a newer Nabu, are refused, and nothing is imported.
        var notZip = Path.Combine(_folder, "not.zip");
        await File.WriteAllTextAsync(notZip, "hello", Ct);
        (await WorkspaceCommands.ImportAsync(_factory.Services, ["workspace", "import", notZip, "--owner", Olive], TextWriter.Null)).Should().Be(WorkspaceCommands.Failed);
        var newer = Path.Combine(_folder, "newer.zip");
        using (var zip = ZipFile.Open(newer, ZipArchiveMode.Create))
        {
            Write(zip, "workspace.json", $$$"""{"format":"nabu.workspace","schemaVersion":3,"generator":"x","exportedUtc":"{{{at}}}","workspace":{"id":"{{{Guid.NewGuid()}}}","name":"Future","createdUtc":"{{{at}}}","settings":{} } }""");
        }

        using var refused = new StringWriter();
        (await WorkspaceCommands.ImportAsync(_factory.Services, ["workspace", "import", newer, "--owner", Olive], refused)).Should().Be(WorkspaceCommands.Failed);
        refused.ToString().Should().Contain("version 3");
        (await Query(db => db.Workspaces.AnyAsync(w => w.Name == "Future", Ct))).Should().BeFalse();

        // Only an Owner or Admin of a workspace imports into it.
        (await WorkspaceCommands.ImportAsync(_factory.Services, ["workspace", "import", file, "--owner", Vic, "--into", "acme"], TextWriter.Null)).Should().Be(WorkspaceCommands.Failed);
        (await WorkspaceCommands.ImportAsync(_factory.Services, ["workspace", "import", file], TextWriter.Null)).Should().Be(WorkspaceCommands.Usage, "--owner is required");
        (await WorkspaceCommands.ExportAsync(_factory.Services, ["workspace", "export", "nowhere", Path.Combine(_folder, "x.zip")], TextWriter.Null)).Should().Be(WorkspaceCommands.Failed);
    }

    /// <summary>
    /// Acme: Finance (Restricted, shared with the Support team to edit and with Vic to view) holding Invoices and Ed's
    /// guide with a section heading, a blurred screenshot, a kept original, a tag and a resolved thread; the Handbook
    /// (open to every member) with Olive's guide; Ed's and Ray's personal spaces with a guide each (Vic may comment on
    /// Ray's); a guide in the trash; Ed's page in Invoices with a block of every kind (one shows the trashed guide), Ray's
    /// page in his personal space and a page in the trash.
    /// </summary>
    private async Task SeedAsync()
    {
        await GuideData.ExecuteAsync(_factory, db => db.Workspaces.Where(w => w.Id == _acme).ExecuteUpdateAsync(
            set => set
                .SetProperty(w => w.BrandColour, "#8a2be2")
                .SetProperty(w => w.ShowNabuCredit, false)
                .SetProperty(w => w.ExportFooter, "Acme Ltd. For internal use only.")
                .SetProperty(w => w.EmbedOrigins, "https://intranet.example.com\nhttps://*.example.org"),
            Ct));
        var finance = await _factory.CreateFolderAsync(_acme, _oliveId, "Finance", restricted: true);
        var invoices = await _factory.CreateFolderAsync(_acme, _oliveId, "Invoices", finance);
        var handbook = await _factory.CreateFolderAsync(_acme, _oliveId, "Handbook");
        _invoice = await _factory.CreateGuideAsync(Ed, "Paying an invoice", invoices.Id, uniqueImage: true);
        await GuideData.ExecuteAsync(_factory, db => db.Guides.Where(g => g.Id == _invoice.Id).ExecuteUpdateAsync(set => set.SetProperty(g => g.Language, "fr-FR"), Ct));
        await _factory.AddSectionAsync(_invoice.Id, "Before you start", 0);
        await _factory.AddCalloutAsync(_invoice.Id, CalloutStyle.Warning, "Check the purchase order first.", 1);
        var original = await _factory.CreateGuideAsync(Olive, "Welcome", handbook.Id, uniqueImage: true);
        await _factory.CreateGuideAsync(Ed, "Ed's draft");
        var rays = await _factory.CreateGuideAsync(Ray, "Ray's notes");
        var old = await _factory.CreateGuideAsync(Olive, "Old guide");
        await _factory.TrashGuideAsync(old.Id, _oliveId);
        await _factory.GrantAsync(_acme, ItemRef.Folder(finance.Id), _vicId, AccessLevel.View, _oliveId);
        await _factory.GrantAsync(_acme, ItemRef.Guide(rays.Id), _vicId, AccessLevel.Comment, _oliveId);
        await SeedPagesAsync(invoices.Id, handbook.Id, old.Id);

        var now = DateTime.UtcNow;
        await GuideData.ExecuteAsync(_factory, async db =>
        {
            var team = new Team { WorkspaceId = _acme, Name = "Support", CreatedUtc = now, CreatedByUserId = _oliveId };
            db.Teams.Add(team);
            db.TeamMembers.Add(new TeamMember { TeamId = team.Id, UserId = _edId, AddedUtc = now });
            db.Grants.Add(new Grant { WorkspaceId = _acme, ItemType = ItemType.Folder, ItemId = finance.Id, PrincipalType = PrincipalType.Team, PrincipalId = team.Id, Level = AccessLevel.Edit, CreatedByUserId = _oliveId, CreatedUtc = now });
            var tag = new Tag { WorkspaceId = _acme, Name = "Billing", NormalizedName = "BILLING", Colour = "blue", CreatedUtc = now, CreatedByUserId = _oliveId };
            db.Tags.Add(tag);
            db.ItemTags.Add(new ItemTag { TagId = tag.Id, ItemType = ItemType.Folder, ItemId = finance.Id });
            db.ItemTags.Add(new ItemTag { TagId = tag.Id, ItemType = ItemType.Guide, ItemId = _invoice.Id });

            // PRV-07: the original kept for Owners and Admins after the blur was flattened (any stored image does here).
            (await db.Steps.SingleAsync(s => s.Id == _invoice.ImageStepId, Ct)).OriginalBlobKey = original.ImageKey;

            var question = new Comment { WorkspaceId = _acme, ItemType = ItemType.Guide, ItemId = _invoice.Id, StepId = _invoice.ImageStepId, AuthorId = _vicId, Body = "Which account do I use?", CreatedUtc = now.AddMinutes(-3), ResolvedUtc = now, ResolvedById = _edId };
            var reply = new Comment { WorkspaceId = _acme, ItemType = ItemType.Guide, ItemId = _invoice.Id, ThreadId = question.Id, AuthorId = _edId, Body = "The usual one, " + MarkdownLite.Mention(_vicId, "vic"), CreatedUtc = now.AddMinutes(-2) };
            db.Comments.AddRange(question, reply, new Comment { WorkspaceId = _acme, ItemType = ItemType.Guide, ItemId = _invoice.Id, AuthorId = _rayId, Body = "Ray was here.", CreatedUtc = now.AddMinutes(-1) });
            db.CommentMentions.Add(new CommentMention { CommentId = reply.Id, UserId = _vicId });
        });
    }

    /// <summary>PAG-01 (ADR 0059): the pages of <see cref="SeedAsync"/>, stored as the page editor stores them.</summary>
    private async Task SeedPagesAsync(Guid invoicesId, Guid handbookId, Guid trashedGuideId)
    {
        string imageKey, fileKey, videoKey;
        ProcessedImage image;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var content = scope.ServiceProvider.GetRequiredService<ContentStore>();
            image = await scope.ServiceProvider.GetRequiredService<IImageProcessor>().ProcessAsync(new MemoryStream(TestImages.UniquePng(64, 48)), new ImageProcessingOptions { Quality = 90 }, Ct);
            imageKey = await content.StoreAsync(image.Data, "webp", Ct);
            fileKey = await content.StoreAsync("Pay in time"u8.ToArray(), "bin", Ct);
            videoKey = await content.StoreAsync(PageApi.Mp4, "mp4", Ct);
        }

        var now = DateTime.UtcNow;
        Page? old = null;
        await GuideData.ExecuteAsync(_factory, async db =>
        {
            var handbook = new Page { WorkspaceId = _acme, FolderId = invoicesId, OwnerId = _edId, Title = "Invoice handbook", Language = "de", CreatedUtc = now, UpdatedUtc = now };
            var raysSpace = await db.Folders.Where(f => f.WorkspaceId == _acme && f.Kind == FolderKind.Personal && f.OwnerUserId == _rayId).Select(f => f.Id).SingleAsync(Ct);
            _raysPage = new Page { WorkspaceId = _acme, FolderId = raysSpace, OwnerId = _rayId, Title = "Ray's page", CreatedUtc = now, UpdatedUtc = now };
            old = new Page { WorkspaceId = _acme, FolderId = handbookId, OwnerId = _oliveId, Title = "Old page", CreatedUtc = now, UpdatedUtc = now };
            db.Pages.AddRange(handbook, _raysPage, old);
            PageBlock[] blocks =
            [
                new() { Kind = PageBlockKind.Heading, Text = "Before you pay", Level = 2 },
                new() { Kind = PageBlockKind.Text, Html = "<p>Check the <strong>order</strong>.</p>", Text = "Check the order." },
                new() { Kind = PageBlockKind.Guide, GuideId = _invoice.Id },
                new() { Kind = PageBlockKind.Guide, GuideId = trashedGuideId },
                new() { Kind = PageBlockKind.Video, VideoProvider = VideoProvider.YouTube, VideoId = "dQw4w9WgXcQ", Text = "The whole process" },
                new() { Kind = PageBlockKind.Image, FileKey = imageKey, ContentType = "image/webp", FileSize = image.Data.Length, Width = image.Width, Height = image.Height, Text = "The invoice form" },
                new() { Kind = PageBlockKind.File, FileKey = fileKey, ContentType = "application/octet-stream", FileSize = 11, FileName = "policy.txt", Text = "The policy" },
                new() { Kind = PageBlockKind.Video, VideoProvider = VideoProvider.Upload, FileKey = videoKey, ContentType = "video/mp4", FileSize = PageApi.Mp4.Length },

                // PAG-01 (ADR 0074): a callout keeps its style, a divider is a divider.
                new() { Kind = PageBlockKind.Callout, CalloutStyle = CalloutStyle.Warning, Html = "<p>Never pay <strong>twice</strong>.</p>", Text = "Never pay twice." },
                new() { Kind = PageBlockKind.Divider },
            ];
            for (var i = 0; i < blocks.Length; i++)
            {
                (blocks[i].PageId, blocks[i].SortOrder, blocks[i].CreatedUtc, blocks[i].UpdatedUtc) = (handbook.Id, i, now, now);
            }

            db.PageBlocks.AddRange(blocks);
            db.PageBlocks.Add(new PageBlock { PageId = _raysPage.Id, Kind = PageBlockKind.Text, Html = "<p>Mine.</p>", Text = "Mine.", CreatedUtc = now, UpdatedUtc = now });
        });

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var access = await scope.ServiceProvider.GetRequiredService<IPermissionService>().FindPageAsync(old!.Id, _oliveId, Ct);
            (await scope.ServiceProvider.GetRequiredService<TrashService>().DeletePageAsync(access!, Ct)).Succeeded.Should().BeTrue();
        }
    }

    private async Task<string> ExportAsync()
    {
        var file = Path.Combine(_folder, "acme" + Nabu.Infrastructure.Workspaces.WorkspaceArchive.FileExtension);
        using var output = new StringWriter();
        (await WorkspaceCommands.ExportAsync(_factory.Services, ["workspace", "export", "acme", file], output)).Should().Be(WorkspaceCommands.Done, output.ToString());
        output.ToString().Should().Contain("4 guides").And.Contain("2 pages").And.NotContain("Not found in storage");
        (await WorkspaceCommands.ExportAsync(_factory.Services, ["workspace", "export", "acme", file], TextWriter.Null)).Should().Be(WorkspaceCommands.Usage, "an existing file is replaced only with --overwrite");
        return file;
    }

    private async Task<AccessLevel> LevelAsync(Guid userId, Guid guideId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPermissionService>().GetLevelAsync(userId, ItemRef.Guide(guideId), Ct);
    }

    private async Task<AccessLevel> PageLevelAsync(Guid userId, Guid pageId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPermissionService>().GetLevelAsync(userId, ItemRef.Page(pageId), Ct);
    }

    private Task<T> Query<T>(Func<NabuDbContext, Task<T>> query) => GuideData.QueryAsync(_factory, query);

    private static void Write(ZipArchive zip, string path, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }
}
