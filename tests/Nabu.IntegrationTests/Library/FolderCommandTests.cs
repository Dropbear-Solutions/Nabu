using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// LIB-03 (ADR 0026): folders are made, renamed, moved and Restricted by the people the permission rule allows, and
/// access follows the tree: moving or restricting a folder changes who can see what is in it, and nothing else.
/// </summary>
public sealed class FolderCommandTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Olive = "owner@example.com";

    private NabuAppFactory _factory = null!;
    private Guid _workspace;
    private Guid _olive;
    private Guid _ed;
    private Guid _vi;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        _olive = await _factory.CreateOwnerOfNewWorkspaceAsync(Olive, "Acme");
        _workspace = await _factory.WorkspaceIdAsync("Acme");
        _ed = await _factory.AddMemberAsync(_workspace, "ed@example.com", WorkspaceRole.Editor);
        _vi = await _factory.AddMemberAsync(_workspace, "vi@example.com", WorkspaceRole.Viewer);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Editors_make_folders_where_they_may_add_things_and_manage_what_they_made()
    {
        var finance = await CreateAsync(_ed, WorkspaceRole.Editor, null, "  Finance   team ");
        finance.Outcome.Should().Be(LibraryOutcome.Done);
        var row = await _factory.FolderAsync(finance.FolderId!.Value);
        (row.Name, row.ParentId, row.Path, row.BoundaryPath, row.Kind).Should().Be(("Finance team", (Guid?)null, Folder.PathFor(null, row.Id), (string?)null, FolderKind.Shared));
        (await LevelAsync(_ed, ItemRef.Folder(row.Id))).Should().Be(AccessLevel.Manage, "whoever makes a folder manages it");
        (await LevelAsync(_vi, ItemRef.Folder(row.Id))).Should().Be(AccessLevel.View);

        var q1 = await CreateAsync(_ed, WorkspaceRole.Editor, row.Id, "Q1");
        (await _factory.FolderAsync(q1.FolderId!.Value)).Path.Should().Be(Folder.PathFor(row.Path, q1.FolderId.Value));

        // Restricted folders: invisible without a grant; with Edit, Ed may add to them and what he adds is Restricted too.
        var board = await _factory.CreateFolderAsync(_workspace, _olive, "Board", restricted: true);
        (await CreateAsync(_ed, WorkspaceRole.Editor, board.Id, "Minutes")).Outcome.Should().Be(LibraryOutcome.NotFound);
        await _factory.GrantAsync(_workspace, ItemRef.Folder(board.Id), _ed, AccessLevel.View, _olive);
        (await CreateAsync(_ed, WorkspaceRole.Editor, board.Id, "Minutes")).Error.Should().Be("You cannot add folders to this folder.");
        await GuideData.ExecuteAsync(_factory, db => db.Grants.Where(g => g.ItemId == board.Id).ExecuteUpdateAsync(set => set.SetProperty(g => g.Level, AccessLevel.Edit), Ct));
        var minutes = await CreateAsync(_ed, WorkspaceRole.Editor, board.Id, "Minutes");
        (await _factory.FolderAsync(minutes.FolderId!.Value)).BoundaryPath.Should().Be(board.Path);

        (await CreateAsync(_vi, WorkspaceRole.Viewer, null, "Mine")).Error.Should().Be("Viewers cannot create folders.");
        foreach (var bad in new[] { "", "   ", new string('x', Folder.NameMaxLength + 1), "Bell\u0007" })
        {
            (await CreateAsync(_ed, WorkspaceRole.Editor, null, bad)).Error.Should().Be($"Enter a folder name of up to {Folder.NameMaxLength} characters.", bad);
        }

        // At most ten deep.
        Guid? parent = null;
        for (var depth = 1; depth <= Folder.MaxDepth; depth++)
        {
            parent = (await CreateAsync(_olive, WorkspaceRole.Owner, parent, $"Level {depth}")).FolderId;
        }

        (await CreateAsync(_olive, WorkspaceRole.Owner, parent, "Too deep")).Error.Should().Be($"Folders can be nested at most {Folder.MaxDepth} deep.");
        (await _factory.EventsAsync("folder.created")).Should().HaveCount(3 + Folder.MaxDepth);

        // Through the API.
        using var ed = new TestBrowser(_factory);
        await ed.SignInAsync("ed@example.com");
        var created = await ed.SendJsonAsync(HttpMethod.Post, "/api/v1/folders", new { parentId = row.Id, name = "Q2" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        (await _factory.FolderAsync(id)).ParentId.Should().Be(row.Id);
        (await ed.SendJsonAsync(HttpMethod.Post, "/api/v1/folders", new { name = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Folders_are_renamed_with_Edit_and_personal_spaces_keep_their_name()
    {
        var finance = await _factory.CreateFolderAsync(_workspace, _olive, "Finance");
        await _factory.CreateGuideAsync(Olive, "In my space");
        var personal = (await _factory.PersonalSpaceAsync(_workspace, _olive))!;

        (await Commands(c => c.RenameAsync(_ed, finance.Id, "Money", Ct))).Error.Should().Be("You need Edit access to this folder to rename it.");
        await _factory.GrantAsync(_workspace, ItemRef.Folder(finance.Id), _ed, AccessLevel.Edit, _olive);
        (await Commands(c => c.RenameAsync(_ed, finance.Id, " Money ", Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        (await _factory.FolderAsync(finance.Id)).Name.Should().Be("Money");
        (await Commands(c => c.RenameAsync(_olive, personal.Id, "Mine", Ct))).Error.Should().Be("A personal space cannot be renamed.");
        (await _factory.EventsAsync("folder.renamed")).Should().ContainSingle();

        using var olive = new TestBrowser(_factory);
        await olive.SignInAsync(Olive);
        (await olive.SendJsonAsync(HttpMethod.Patch, $"/api/v1/folders/{finance.Id}", new { name = "Finance" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _factory.FolderAsync(finance.Id)).Name.Should().Be("Finance");
    }

    [Fact]
    public async Task Moving_a_folder_takes_everything_in_it_and_access_follows_the_new_place()
    {
        var finance = await _factory.CreateFolderAsync(_workspace, _olive, "Finance");
        var payroll = await _factory.CreateFolderAsync(_workspace, _olive, "Payroll", finance);
        var slips = await _factory.CreateFolderAsync(_workspace, _olive, "Slips", payroll);
        var board = await _factory.CreateFolderAsync(_workspace, _olive, "Board", restricted: true);
        var guide = await _factory.CreateGuideAsync(Olive, "Read a payslip", slips.Id);
        (await LevelAsync(_vi, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.View);

        // Ed cannot move what he does not manage, nor into a folder he cannot see.
        (await Commands(c => c.MoveAsync(_ed, payroll.Id, board.Id, Ct))).Error.Should().Be("You need Manage access to this folder to move it.");
        await _factory.GrantAsync(_workspace, ItemRef.Folder(payroll.Id), _ed, AccessLevel.Manage, _olive);
        (await Commands(c => c.MoveAsync(_ed, payroll.Id, board.Id, Ct))).Outcome.Should().Be(LibraryOutcome.NotFound);

        // Olive moves Payroll into Board: paths and boundaries change for the whole subtree.
        (await Commands(c => c.MoveAsync(_olive, payroll.Id, board.Id, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        var payrollNow = await _factory.FolderAsync(payroll.Id);
        (payrollNow.ParentId, payrollNow.Path, payrollNow.BoundaryPath).Should().Be((board.Id, Folder.PathFor(board.Path, payroll.Id), board.Path));
        var slipsNow = await _factory.FolderAsync(slips.Id);
        (slipsNow.Path, slipsNow.BoundaryPath).Should().Be((Folder.PathFor(payrollNow.Path, slips.Id), board.Path));
        (await LevelAsync(_vi, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.None, "Board is Restricted");
        (await LevelAsync(_ed, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.Manage, "his grant on Payroll moved with it");

        (await Commands(c => c.MoveAsync(_olive, board.Id, slips.Id, Ct))).Error.Should().Be("A folder cannot be moved into itself or into a folder inside it.");
        (await Commands(c => c.MoveAsync(_olive, payroll.Id, null, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        payrollNow = await _factory.FolderAsync(payroll.Id);
        (payrollNow.ParentId, payrollNow.Path, payrollNow.BoundaryPath).Should().Be(((Guid?)null, Folder.PathFor(null, payroll.Id), (string?)null));
        (await _factory.FolderAsync(slips.Id)).BoundaryPath.Should().BeNull();

        // A subtree that would end up more than ten deep stays where it is.
        Guid? deep = null;
        for (var depth = 1; depth < Folder.MaxDepth; depth++)
        {
            deep = (await Commands(c => c.CreateAsync(_workspace, _olive, WorkspaceRole.Owner, deep, $"Level {depth}", Ct))).FolderId;
        }

        (await Commands(c => c.MoveAsync(_olive, payroll.Id, deep, Ct))).Error.Should().Be($"Folders can be nested at most {Folder.MaxDepth} deep.");
        (await _factory.EventsAsync("folder.moved")).Should().HaveCount(2);

        using var olive = new TestBrowser(_factory);
        await olive.SignInAsync(Olive);
        (await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/folders/{payroll.Id}/parent", new { parentId = finance.Id })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _factory.FolderAsync(payroll.Id)).ParentId.Should().Be(finance.Id);
    }

    [Fact]
    public async Task Restricting_a_folder_stops_what_comes_from_above_and_opening_it_brings_it_back()
    {
        var finance = await _factory.CreateFolderAsync(_workspace, _olive, "Finance");
        var payroll = await _factory.CreateFolderAsync(_workspace, _olive, "Payroll", finance);
        var secret = await _factory.CreateFolderAsync(_workspace, _olive, "Secret", payroll, restricted: true);
        var slips = await _factory.CreateFolderAsync(_workspace, _olive, "Slips", payroll);
        await _factory.GrantAsync(_workspace, ItemRef.Folder(finance.Id), _ed, AccessLevel.Edit, _olive);
        var guide = await _factory.CreateGuideAsync(Olive, "Read a payslip", slips.Id);

        (await Commands(c => c.SetRestrictedAsync(_ed, payroll.Id, true, Ct))).Error.Should().Be("You need Manage access to this folder to change who can see it.");
        (await Commands(c => c.SetRestrictedAsync(_olive, payroll.Id, true, Ct))).Outcome.Should().Be(LibraryOutcome.Done);

        (await _factory.FolderAsync(payroll.Id)).IsRestricted.Should().BeTrue();
        (await _factory.FolderAsync(slips.Id)).BoundaryPath.Should().Be(payroll.Path);
        (await _factory.FolderAsync(secret.Id)).BoundaryPath.Should().Be(secret.Path, "a Restricted folder inside keeps its own boundary");
        (await LevelAsync(_vi, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.None);
        (await LevelAsync(_ed, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.None, "his grant on Finance no longer reaches inside");

        (await Commands(c => c.SetRestrictedAsync(_olive, payroll.Id, false, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        (await _factory.FolderAsync(slips.Id)).BoundaryPath.Should().BeNull();
        (await _factory.FolderAsync(secret.Id)).BoundaryPath.Should().Be(secret.Path);
        (await LevelAsync(_vi, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.View);
        (await LevelAsync(_ed, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.Edit);

        await _factory.CreateGuideAsync(Olive, "In my space");
        var personal = (await _factory.PersonalSpaceAsync(_workspace, _olive))!;
        (await Commands(c => c.SetRestrictedAsync(_olive, personal.Id, false, Ct))).Error.Should().Be("A personal space is always restricted.");
        (await _factory.EventsAsync("folder.restriction_changed")).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_guide_moves_into_a_folder_its_manager_may_add_to_and_access_follows_it()
    {
        var finance = await _factory.CreateFolderAsync(_workspace, _olive, "Finance");
        var board = await _factory.CreateFolderAsync(_workspace, _olive, "Board", restricted: true);
        var olives = await _factory.CreateGuideAsync(Olive, "Olive's guide");
        var eds = await _factory.CreateGuideAsync("ed@example.com", "Ed's guide");
        (await LevelAsync(_vi, ItemRef.Guide(olives.Id))).Should().Be(AccessLevel.None, "it is in Olive's personal space");

        (await MoveGuideAsync(_olive, olives.Id, finance.Id)).Outcome.Should().Be(LibraryOutcome.Done);
        (await _factory.GuideRowAsync(olives.Id)).FolderId.Should().Be(finance.Id);
        (await LevelAsync(_vi, ItemRef.Guide(olives.Id))).Should().Be(AccessLevel.View);

        (await MoveGuideAsync(_ed, olives.Id, finance.Id)).Error.Should().Be("You need Manage access to this guide to move it.");
        (await MoveGuideAsync(_ed, eds.Id, board.Id)).Outcome.Should().Be(LibraryOutcome.NotFound);
        await _factory.GrantAsync(_workspace, ItemRef.Folder(board.Id), _ed, AccessLevel.View, _olive);
        (await MoveGuideAsync(_ed, eds.Id, board.Id)).Error.Should().Be("You cannot move guides into that folder.");

        using var ed = new TestBrowser(_factory);
        await ed.SignInAsync("ed@example.com");
        (await ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{eds.Id}/folder", new { folderId = finance.Id })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _factory.GuideRowAsync(eds.Id)).FolderId.Should().Be(finance.Id);
        (await _factory.EventsAsync("guide.moved")).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_tree_shows_each_person_the_folders_they_can_see()
    {
        var finance = await _factory.CreateFolderAsync(_workspace, _olive, "Finance");
        var payroll = await _factory.CreateFolderAsync(_workspace, _olive, "Payroll", finance, restricted: true);
        var slips = await _factory.CreateFolderAsync(_workspace, _olive, "Slips", payroll);
        var board = await _factory.CreateFolderAsync(_workspace, _olive, "Board", restricted: true);
        await _factory.GrantAsync(_workspace, ItemRef.Folder(board.Id), _ed, AccessLevel.View, _olive);
        await _factory.GrantAsync(_workspace, ItemRef.Folder(slips.Id), _ed, AccessLevel.Edit, _olive);
        await _factory.CreateGuideAsync(Olive, "Olive's");
        await _factory.CreateGuideAsync("ed@example.com", "Ed's");

        var vi = await TreeAsync(_vi, WorkspaceRole.Viewer);
        vi.Select(f => f.Name).Should().Equal("Finance");
        vi.Single().CanCreateIn.Should().BeFalse("Viewers add nothing");

        var ed = await TreeAsync(_ed, WorkspaceRole.Editor);
        ed.Select(f => f.Kind == FolderKind.Personal ? "personal" : f.Name).Should().Equal("personal", "Board", "Finance", "Slips");
        ed.Single(f => f.Name == "Slips").ParentId.Should().BeNull("Ed cannot see Payroll, so nothing shows of it");
        ed.Single(f => f.Name == "Finance").CanCreateIn.Should().BeTrue("Finance is open to Editors");
        ed.Single(f => f.Name == "Board").CanCreateIn.Should().BeFalse("View is not enough inside a Restricted folder");
        ed.Single(f => f.Name == "Slips").CanCreateIn.Should().BeTrue();
        ed.Single(f => f.Kind == FolderKind.Personal).OwnerUserId.Should().Be(_ed);

        var olive = await TreeAsync(_olive, WorkspaceRole.Owner);
        olive.Select(f => f.Kind == FolderKind.Personal ? "personal of " + f.OwnerName : f.Name)
            .Should().Equal("personal of owner", "Board", "Finance", "Payroll", "Slips", "personal of ed");
        olive.Single(f => f.Name == "Slips").ParentId.Should().Be(payroll.Id);
        olive.Should().OnlyContain(f => f.Level == AccessLevel.Manage);

        using var browser = new TestBrowser(_factory);
        await browser.SignInAsync("ed@example.com");
        var response = await browser.SendJsonAsync(HttpMethod.Get, "/api/v1/folders");
        var json = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().ToList();
        json.Select(f => f.GetProperty("name").GetString()).Should().Equal("Personal", "Board", "Finance", "Slips");
        json[0].GetProperty("mine").GetBoolean().Should().BeTrue();
        json.Single(f => f.GetProperty("name").GetString() == "Board").GetProperty("permission").GetString().Should().Be("View");
    }

    private Task<FolderResult> CreateAsync(Guid userId, WorkspaceRole role, Guid? parentId, string name) =>
        Commands(c => c.CreateAsync(_workspace, userId, role, parentId, name, Ct));

    private async Task<FolderResult> MoveGuideAsync(Guid userId, Guid guideId, Guid folderId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var access = await scope.ServiceProvider.GetRequiredService<IPermissionService>().FindGuideAsync(guideId, userId, Ct);
        access.Should().NotBeNull();
        return await scope.ServiceProvider.GetRequiredService<FolderCommands>().MoveGuideAsync(access!, folderId, Ct);
    }

    private Task<IReadOnlyList<FolderView>> TreeAsync(Guid userId, WorkspaceRole role) =>
        Commands(c => c.TreeAsync(_workspace, userId, role, Ct));

    private async Task<T> Commands<T>(Func<FolderCommands, Task<T>> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<FolderCommands>());
    }

    private async Task<AccessLevel> LevelAsync(Guid userId, ItemRef item)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPermissionService>().GetLevelAsync(userId, item, Ct);
    }
}
