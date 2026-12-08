using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Dom;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// LIB-08 (ADR 0031): the trash. A deletion is one entry that restores and purges exactly what it took; restoring never
/// gives anyone access they did not have; entries leave for good when their workspace's retention ends.
/// </summary>
public sealed class TrashTests(SqlServerFixture sql)
{
    private const string Owner = "owner@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_guide_moved_to_the_trash_disappears_everywhere_and_undo_brings_it_back_whole()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var guide = await factory.CreateGuideAsync(Owner, "How to file an expense");
        using var owner = new TestBrowser(factory);
        (await owner.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var link = await owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" });
        link.IsSuccessStatusCode.Should().BeTrue();
        var shareUrl = new Uri((await link.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("url").GetString()!).PathAndQuery;
        using var anonymous = new TestBrowser(factory);

        // "Move to trash" in the viewer asks first, then goes back to the library.
        var viewer = await owner.OpenAsync($"/guides/{guide.Id}");
        viewer.QuerySelector("form[action*='handler=Trash']")!.GetAttribute("data-confirm").Should().Contain("How to file an expense");
        var moved = await owner.SubmitAsync("form[action*='handler=Trash']");
        TestBrowser.Location(moved).Should().Be("/w/acme");

        foreach (var url in new[] { $"/guides/{guide.Id}", $"/guides/{guide.Id}/edit", $"/api/v1/guides/{guide.Id}" })
        {
            (await owner.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
        }

        (await anonymous.GetAsync(shareUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var library = await owner.OpenAsync("/");
        library.QuerySelector("#library-results")!.TextContent.Should().NotContain("How to file an expense");
        owner.Messages().Should().Contain("“How to file an expense” was moved to the trash.");

        // "Undo", right there, restores it with its steps and its link.
        owner.Page!.QuerySelector(".alert")!.OuterHtml.Should().Contain("undo-delete");
        var undo = (IHtmlFormElement)owner.Page!.QuerySelector("#undo-delete")!.Closest("form")!;
        TestBrowser.Location(await owner.SubmitAsync(undo)).Should().Be("/w/acme");
        (await owner.GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await anonymous.GetAsync(shareUrl)).StatusCode.Should().Be(HttpStatusCode.OK, "the link works again");
        (await factory.QueryAsync(db => db.Steps.CountAsync(s => s.GuideId == guide.Id, Ct))).Should().Be(2);
        (await factory.QueryAsync(db => db.TrashEntries.AnyAsync(Ct))).Should().BeFalse();
        (await factory.EventsAsync("guide.deleted")).Should().ContainSingle();
        (await factory.EventsAsync("guide.restored")).Should().ContainSingle();
    }

    [Fact]
    public async Task The_trash_page_lists_deletions_newest_first_and_restores_or_deletes_them_forever()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var keep = await factory.CreateGuideAsync(Owner, "Keep me");
        var drop = await factory.CreateGuideAsync(Owner, "Drop me");
        await factory.TrashGuideAsync(keep.Id, ownerId);
        await factory.TrashGuideAsync(drop.Id, ownerId);
        using var owner = new TestBrowser(factory);
        await owner.SignInAsync(Owner);

        var page = await owner.OpenAsync("/trash");
        page.QuerySelectorAll("tr[data-trash-entry] th").Select(th => th.TextContent.Trim()).Should().Equal("Guide: Drop me", "Guide: Keep me");
        page.QuerySelector("tr[data-trash-entry]")!.TextContent.Should().Contain("Your personal space");
        page.QuerySelector("main, body")!.TextContent.Should().Contain("stay here for 30 days");

        TestBrowser.Location(await owner.SubmitAsync(owner.FormNear("form[action*='handler=Restore']", "Keep me"))).Should().Be("/w/acme/trash");
        await owner.OpenAsync("/trash");
        owner.Messages().Should().Contain("“Keep me” was restored.");

        var forever = owner.FormNear("form[action*='handler=DeleteForever']", "Drop me");
        forever.GetAttribute("data-confirm").Should().Contain("cannot be undone");
        await owner.SubmitAsync(forever);
        page = await owner.OpenAsync("/trash");
        owner.Messages().Should().Contain("“Drop me” was deleted forever.");
        page.QuerySelector("#trash-empty").Should().NotBeNull();

        (await factory.GuideRowAsync(keep.Id)).DeletedUtc.Should().BeNull();
        (await factory.QueryAsync(db => db.Guides.AnyAsync(g => g.Id == drop.Id, Ct))).Should().BeFalse();
        (await factory.EventsAsync("guide.purged")).Should().ContainSingle().Which.Should().Contain("\"reason\":\"manual\"");
    }

    [Fact]
    public async Task Deleting_a_folder_takes_everything_in_it_and_restoring_it_brings_back_exactly_that()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        var finance = await factory.CreateFolderAsync(workspaceId, ownerId, "Finance");
        var expenses = await factory.CreateFolderAsync(workspaceId, ownerId, "Expenses", finance);
        var budget = await factory.CreateGuideAsync(Owner, "Budget", finance.Id);
        var receipts = await factory.CreateGuideAsync(Owner, "Receipts", expenses.Id);
        var old = await factory.CreateGuideAsync(Owner, "Old receipts", expenses.Id);
        var oldEntry = await factory.TrashGuideAsync(old.Id, ownerId);

        var entry = await factory.TrashFolderAsync(finance.Id, ownerId);

        (await factory.QueryAsync(db => db.TrashEntries.CountAsync(Ct))).Should().Be(2, "each deletion is one entry");
        foreach (var folder in new[] { finance.Id, expenses.Id })
        {
            (await factory.FolderAsync(folder)).TrashEntryId.Should().Be(entry);
        }

        foreach (var guide in new[] { budget.Id, receipts.Id })
        {
            (await factory.GuideRowAsync(guide)).TrashEntryId.Should().Be(entry);
        }

        (await factory.GuideRowAsync(old.Id)).TrashEntryId.Should().Be(oldEntry, "it was deleted on its own before");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var permissions = scope.ServiceProvider.GetRequiredService<IPermissionService>();
            (await permissions.GetLevelAsync(ownerId, ItemRef.Guide(receipts.Id), Ct)).Should().Be(AccessLevel.None, "nothing in the trash is there for anyone");
            (await permissions.GetLevelAsync(ownerId, ItemRef.Folder(expenses.Id), Ct)).Should().Be(AccessLevel.None);
        }

        var result = await factory.WithTrashAsync(t => t.RestoreAsync(ownerId, entry, Ct));

        result.Outcome.Should().Be(LibraryOutcome.Done);
        result.Name.Should().Be("Finance");
        result.FolderId.Should().BeNull("it was at the top level");
        result.MovedToPersonalSpace.Should().BeFalse();
        foreach (var folder in new[] { finance.Id, expenses.Id })
        {
            var row = await factory.FolderAsync(folder);
            (row.DeletedUtc, row.TrashEntryId).Should().Be((null, null));
        }

        foreach (var guide in new[] { budget.Id, receipts.Id })
        {
            var row = await factory.GuideRowAsync(guide);
            (row.DeletedUtc, row.TrashEntryId).Should().Be((null, null));
        }

        (await factory.GuideRowAsync(old.Id)).TrashEntryId.Should().Be(oldEntry, "a restore brings back exactly what was deleted with it");
        (await factory.QueryAsync(db => db.TrashEntries.Select(e => e.Id).ToListAsync(Ct))).Should().Equal(oldEntry);
        (await factory.EventsAsync("folder.deleted")).Should().ContainSingle();
        (await factory.EventsAsync("folder.restored")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_guide_whose_folder_is_in_the_trash_is_restored_to_the_personal_space_of_the_person_restoring_it()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        var adaId = await factory.AddMemberAsync(workspaceId, "ada@example.com", WorkspaceRole.Admin);
        var finance = await factory.CreateFolderAsync(workspaceId, ownerId, "Finance");
        var guide = await factory.CreateGuideAsync(Owner, "Budget", finance.Id);
        var guideEntry = await factory.TrashGuideAsync(guide.Id, ownerId);
        await factory.TrashFolderAsync(finance.Id, ownerId);

        var result = await factory.WithTrashAsync(t => t.RestoreAsync(adaId, guideEntry, Ct));

        result.Outcome.Should().Be(LibraryOutcome.Done);
        result.MovedToPersonalSpace.Should().BeTrue();
        var personal = await factory.PersonalSpaceAsync(workspaceId, adaId);
        personal.Should().NotBeNull();
        result.FolderId.Should().Be(personal!.Id);
        var row = await factory.GuideRowAsync(guide.Id);
        (row.FolderId, row.DeletedUtc).Should().Be((personal.Id, null));
        await using var scope = factory.Services.CreateAsyncScope();
        var permissions = scope.ServiceProvider.GetRequiredService<IPermissionService>();
        (await permissions.GetLevelAsync(ownerId, ItemRef.Guide(guide.Id), Ct)).Should().Be(AccessLevel.Manage, "the owner of a workspace manages everything");
        (await permissions.GetLevelAsync(adaId, ItemRef.Guide(guide.Id), Ct)).Should().Be(AccessLevel.Manage);
    }

    [Fact]
    public async Task A_folder_whose_parent_is_in_the_trash_is_restored_into_the_personal_space_and_nobody_gains_access()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        var edId = await factory.AddMemberAsync(workspaceId, "ed@example.com", WorkspaceRole.Editor);
        var viId = await factory.AddMemberAsync(workspaceId, "vi@example.com", WorkspaceRole.Viewer);

        // Finance > Payroll (Restricted) > Slips, and Finance > Travel > Trips. Ed may edit Travel.
        var finance = await factory.CreateFolderAsync(workspaceId, ownerId, "Finance");
        var payroll = await factory.CreateFolderAsync(workspaceId, ownerId, "Payroll", finance, restricted: true);
        var slips = await factory.CreateFolderAsync(workspaceId, ownerId, "Slips", payroll);
        var travel = await factory.CreateFolderAsync(workspaceId, ownerId, "Travel", finance);
        var trips = await factory.CreateFolderAsync(workspaceId, ownerId, "Trips", travel);
        await factory.GrantAsync(workspaceId, ItemRef.Folder(travel.Id), edId, AccessLevel.Edit, ownerId);
        var tripGuide = await factory.CreateGuideAsync(Owner, "Book a trip", trips.Id);
        var slipGuide = await factory.CreateGuideAsync(Owner, "Read a payslip", slips.Id);
        var payrollEntry = await factory.TrashFolderAsync(payroll.Id, ownerId);
        var travelEntry = await factory.TrashFolderAsync(travel.Id, ownerId);
        await factory.TrashFolderAsync(finance.Id, ownerId);

        (await factory.WithTrashAsync(t => t.RestoreAsync(ownerId, payrollEntry, Ct))).MovedToPersonalSpace.Should().BeTrue();
        (await factory.WithTrashAsync(t => t.RestoreAsync(ownerId, travelEntry, Ct))).MovedToPersonalSpace.Should().BeTrue();

        // Paths and boundaries are rewritten for the whole subtree.
        var personal = (await factory.PersonalSpaceAsync(workspaceId, ownerId))!;
        var payrollNow = await factory.FolderAsync(payroll.Id);
        payrollNow.ParentId.Should().Be(personal.Id);
        payrollNow.Path.Should().Be(Folder.PathFor(personal.Path, payroll.Id));
        payrollNow.BoundaryPath.Should().Be(payrollNow.Path, "a Restricted folder is its own boundary");
        var slipsNow = await factory.FolderAsync(slips.Id);
        slipsNow.Path.Should().Be(Folder.PathFor(payrollNow.Path, slips.Id));
        slipsNow.BoundaryPath.Should().Be(payrollNow.Path);
        var travelNow = await factory.FolderAsync(travel.Id);
        travelNow.Path.Should().Be(Folder.PathFor(personal.Path, travel.Id));
        travelNow.BoundaryPath.Should().Be(personal.Path, "a personal space is Restricted");
        (await factory.FolderAsync(trips.Id)).BoundaryPath.Should().Be(personal.Path);

        // Ed keeps what his grant on Travel gives him; Vi's role default no longer reaches into a personal space.
        await using var scope = factory.Services.CreateAsyncScope();
        var permissions = scope.ServiceProvider.GetRequiredService<IPermissionService>();
        (await permissions.GetLevelAsync(edId, ItemRef.Guide(tripGuide.Id), Ct)).Should().Be(AccessLevel.Edit);
        (await permissions.GetLevelAsync(viId, ItemRef.Guide(tripGuide.Id), Ct)).Should().Be(AccessLevel.None);
        (await permissions.GetLevelAsync(edId, ItemRef.Guide(slipGuide.Id), Ct)).Should().Be(AccessLevel.None);
        (await permissions.GetLevelAsync(ownerId, ItemRef.Guide(slipGuide.Id), Ct)).Should().Be(AccessLevel.Manage);
    }

    [Fact]
    public async Task Only_people_who_could_manage_an_item_see_it_in_the_trash_restore_it_or_delete_it_forever()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        var adaId = await factory.AddMemberAsync(workspaceId, "ada@example.com", WorkspaceRole.Admin);
        var edId = await factory.AddMemberAsync(workspaceId, "ed@example.com", WorkspaceRole.Editor);
        var emId = await factory.AddMemberAsync(workspaceId, "em@example.com", WorkspaceRole.Editor);
        var viId = await factory.AddMemberAsync(workspaceId, "vi@example.com", WorkspaceRole.Viewer);
        var finance = await factory.CreateFolderAsync(workspaceId, ownerId, "Finance");
        var hr = await factory.CreateFolderAsync(workspaceId, ownerId, "HR", restricted: true);
        await factory.GrantAsync(workspaceId, ItemRef.Folder(finance.Id), edId, AccessLevel.Manage, ownerId);
        await factory.GrantAsync(workspaceId, ItemRef.Folder(finance.Id), emId, AccessLevel.Edit, ownerId);
        await factory.GrantAsync(workspaceId, ItemRef.Folder(hr.Id), viId, AccessLevel.Manage, ownerId);
        var inFinance = await factory.CreateGuideAsync(Owner, "Budget", finance.Id);
        var inHr = await factory.CreateGuideAsync(Owner, "Leave", hr.Id);
        var emsOwn = await factory.CreateGuideAsync(Owner, "Em's notes", finance.Id);
        await GuideData.ExecuteAsync(factory, db => db.Guides.Where(g => g.Id == emsOwn.Id).ExecuteUpdateAsync(set => set.SetProperty(g => g.OwnerId, emId), Ct));
        var financeEntry = await factory.TrashGuideAsync(inFinance.Id, ownerId);
        var hrEntry = await factory.TrashGuideAsync(inHr.Id, ownerId);
        var emsEntry = await factory.TrashGuideAsync(emsOwn.Id, emId);
        var folderEntry = await factory.TrashFolderAsync(hr.Id, ownerId);

        async Task<List<Guid>> VisibleAsync(Guid userId, WorkspaceRole role) =>
            [.. (await factory.WithTrashAsync(t => t.ListAsync(workspaceId, userId, role, after: null, Ct))).Items.Select(i => i.EntryId)];

        (await VisibleAsync(ownerId, WorkspaceRole.Owner)).Should().BeEquivalentTo([financeEntry, hrEntry, emsEntry, folderEntry]);
        (await VisibleAsync(adaId, WorkspaceRole.Admin)).Should().BeEquivalentTo([financeEntry, hrEntry, emsEntry, folderEntry]);
        (await VisibleAsync(edId, WorkspaceRole.Editor)).Should().BeEquivalentTo([financeEntry, emsEntry], "Manage on Finance reaches the guides in it");
        (await VisibleAsync(emId, WorkspaceRole.Editor)).Should().BeEquivalentTo([emsEntry], "Edit is not enough; owning the guide is");
        (await VisibleAsync(viId, WorkspaceRole.Viewer)).Should().BeEmpty("a Viewer never manages anything, whatever a grant says");

        // The SQL list agrees with the per-item rule for every person and entry.
        foreach (var (userId, role) in new[] { (ownerId, WorkspaceRole.Owner), (adaId, WorkspaceRole.Admin), (edId, WorkspaceRole.Editor), (emId, WorkspaceRole.Editor), (viId, WorkspaceRole.Viewer) })
        {
            var listed = await VisibleAsync(userId, role);
            foreach (var (entryId, item) in new[] { (financeEntry, ItemRef.Guide(inFinance.Id)), (hrEntry, ItemRef.Guide(inHr.Id)), (emsEntry, ItemRef.Guide(emsOwn.Id)), (folderEntry, ItemRef.Folder(hr.Id)) })
            {
                await using var scope = factory.Services.CreateAsyncScope();
                var level = (await scope.ServiceProvider.GetRequiredService<IPermissionService>().GetLevelsIgnoringTrashAsync(userId, [item], Ct))[item];
                listed.Contains(entryId).Should().Be(level >= AccessLevel.Manage, $"{role} {userId} and entry of {item}");
            }
        }

        // Anyone else gets "not found", and nothing changes.
        (await factory.WithTrashAsync(t => t.RestoreAsync(emId, financeEntry, Ct))).Outcome.Should().Be(LibraryOutcome.NotFound);
        (await factory.WithTrashAsync(t => t.DeleteForeverAsync(viId, folderEntry, Ct))).Outcome.Should().Be(LibraryOutcome.NotFound);
        (await factory.QueryAsync(db => db.TrashEntries.CountAsync(Ct))).Should().Be(4);
        using var em = new TestBrowser(factory);
        await em.SignInAsync("em@example.com");
        await em.OpenAsync("/trash");
        await em.PostAsync($"/w/acme/trash?id={financeEntry}&handler=Restore", new Dictionary<string, string?>());
        await em.OpenAsync("/trash");
        em.Messages().Should().Contain("That item is no longer in the trash.");
        (await factory.GuideRowAsync(inFinance.Id)).DeletedUtc.Should().NotBeNull();

        // Ed restores what he may manage.
        (await factory.WithTrashAsync(t => t.RestoreAsync(edId, financeEntry, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
    }

    [Fact]
    public async Task A_personal_space_cannot_be_deleted_and_folders_need_Manage()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        var edId = await factory.AddMemberAsync(workspaceId, "ed@example.com", WorkspaceRole.Editor);
        await factory.CreateGuideAsync(Owner, "Mine");
        var personal = (await factory.PersonalSpaceAsync(workspaceId, ownerId))!;
        var finance = await factory.CreateFolderAsync(workspaceId, ownerId, "Finance");
        var locked = await factory.CreateFolderAsync(workspaceId, ownerId, "Locked", restricted: true);

        var personalResult = await factory.WithTrashAsync(t => t.DeleteFolderAsync(ownerId, personal.Id, Ct));
        (personalResult.Outcome, personalResult.Error).Should().Be((LibraryOutcome.Refused, "A personal space cannot be deleted."));
        var viewOnly = await factory.WithTrashAsync(t => t.DeleteFolderAsync(edId, finance.Id, Ct));
        (viewOnly.Outcome, viewOnly.Error).Should().Be((LibraryOutcome.Refused, "You need Manage access to this folder to delete it."));
        (await factory.WithTrashAsync(t => t.DeleteFolderAsync(edId, locked.Id, Ct))).Outcome.Should().Be(LibraryOutcome.NotFound, "Ed cannot see it");
        (await factory.QueryAsync(db => db.TrashEntries.AnyAsync(Ct))).Should().BeFalse();
    }

    [Fact]
    public async Task Delete_forever_removes_a_guide_with_everything_that_belongs_to_it()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        var edId = await factory.AddMemberAsync(workspaceId, "ed@example.com", WorkspaceRole.Editor);
        var guide = await factory.CreateGuideAsync(Owner, "Deleted for good", uniqueImage: true);
        await factory.CreateLinkAsync(guide.Id, LinkAccess.Anyone);
        await factory.GrantAsync(workspaceId, ItemRef.Guide(guide.Id), edId, AccessLevel.Edit, ownerId);
        var exportKey = $"exports/{guide.Id:N}/{Guid.NewGuid():N}.zip";
        await factory.Services.GetRequiredService<IBlobStore>().PutAsync(exportKey, new MemoryStream([1, 2, 3]), Ct);
        await GuideData.ExecuteAsync(factory, db =>
        {
            var tag = new Tag { WorkspaceId = workspaceId, Name = "Finance", NormalizedName = "FINANCE", CreatedUtc = DateTime.UtcNow, CreatedByUserId = ownerId };
            db.Tags.Add(tag);
            db.ItemTags.Add(new ItemTag { TagId = tag.Id, ItemType = ItemType.Guide, ItemId = guide.Id });
            db.Favourites.Add(new Favourite { UserId = ownerId, ItemType = ItemType.Guide, ItemId = guide.Id, CreatedUtc = DateTime.UtcNow });
            db.ExportFiles.Add(new ExportFile { GuideId = guide.Id, RequestedByUserId = ownerId, Format = ExportFormat.Markdown, Status = ExportStatus.Succeeded, BlobKey = exportKey, CreatedUtc = DateTime.UtcNow, ExpiresUtc = DateTime.UtcNow.AddDays(1) });
            db.Recordings.Add(new Recording { WorkspaceId = workspaceId, UserId = ownerId, Status = RecordingStatus.Complete, StartedUtc = DateTime.UtcNow, GuideId = guide.Id });
            return Task.CompletedTask;
        });
        var entry = await factory.TrashGuideAsync(guide.Id, ownerId);

        (await factory.WithTrashAsync(t => t.DeleteForeverAsync(ownerId, entry, Ct))).Should().Be(new TrashResult(LibraryOutcome.Done, Name: "Deleted for good"));

        await GuideData.QueryAsync(factory, async db =>
        {
            (await db.Guides.AnyAsync(g => g.Id == guide.Id, Ct)).Should().BeFalse();
            (await db.Steps.IgnoreQueryFilters().AnyAsync(s => s.GuideId == guide.Id, Ct)).Should().BeFalse();
            (await db.ShareLinks.AnyAsync(l => l.GuideId == guide.Id, Ct)).Should().BeFalse();
            (await db.ExportFiles.AnyAsync(e => e.GuideId == guide.Id, Ct)).Should().BeFalse();
            (await db.Grants.AnyAsync(g => g.ItemId == guide.Id, Ct)).Should().BeFalse();
            (await db.ItemTags.AnyAsync(Ct)).Should().BeFalse();
            (await db.Favourites.AnyAsync(Ct)).Should().BeFalse();
            (await db.Tags.CountAsync(Ct)).Should().Be(1, "the tag itself stays");
            (await db.TrashEntries.AnyAsync(Ct)).Should().BeFalse();
            (await db.Recordings.SingleAsync(Ct)).GuideId.Should().BeNull("the recording only loses its link to the guide");
            return true;
        });
        (await factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(exportKey, Ct)).Should().BeFalse("an export belongs to its guide alone");

        // ADR 0027: the screenshot goes once nothing has shown it for a day.
        await factory.SweepImagesAsync(DateTime.UtcNow);
        (await factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(guide.ImageKey, Ct)).Should().BeTrue();
        await factory.SweepImagesAsync(DateTime.UtcNow.AddDays(2));
        (await factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(guide.ImageKey, Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task A_folder_is_deleted_forever_only_after_older_deletions_inside_it()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        var finance = await factory.CreateFolderAsync(workspaceId, ownerId, "Finance");
        var expenses = await factory.CreateFolderAsync(workspaceId, ownerId, "Expenses", finance);
        var budget = await factory.CreateGuideAsync(Owner, "Budget", expenses.Id);
        var old = await factory.CreateGuideAsync(Owner, "Old receipts", expenses.Id);
        var oldEntry = await factory.TrashGuideAsync(old.Id, ownerId);
        var entry = await factory.TrashFolderAsync(finance.Id, ownerId);

        var refused = await factory.WithTrashAsync(t => t.DeleteForeverAsync(ownerId, entry, Ct));
        refused.Outcome.Should().Be(LibraryOutcome.Refused);
        refused.Error.Should().Contain("deleted on their own earlier");
        (await factory.QueryAsync(db => db.Folders.CountAsync(f => f.Id == finance.Id || f.Id == expenses.Id, Ct))).Should().Be(2, "nothing was removed");

        (await factory.WithTrashAsync(t => t.DeleteForeverAsync(ownerId, oldEntry, Ct))).Outcome.Should().Be(LibraryOutcome.Done);
        (await factory.WithTrashAsync(t => t.DeleteForeverAsync(ownerId, entry, Ct))).Outcome.Should().Be(LibraryOutcome.Done);

        (await factory.QueryAsync(db => db.Folders.AnyAsync(f => f.Id == finance.Id || f.Id == expenses.Id, Ct))).Should().BeFalse();
        (await factory.QueryAsync(db => db.Guides.AnyAsync(g => g.Id == budget.Id || g.Id == old.Id, Ct))).Should().BeFalse();
        (await factory.EventsAsync("folder.purged")).Should().ContainSingle();
    }

    [Fact]
    public async Task Items_leave_the_trash_when_their_workspace_retention_ends()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var acme = await factory.WorkspaceIdAsync("Acme");
        var globexOwner = await factory.CreateOwnerOfNewWorkspaceAsync("gina@globex.example", "Globex");
        await GuideData.ExecuteAsync(factory, db => db.Workspaces.Where(w => w.Id == acme).ExecuteUpdateAsync(set => set.SetProperty(w => w.TrashRetentionDays, 7), Ct));

        var acmeWeek = await factory.CreateGuideAsync(Owner, "Acme, 8 days ago");
        var acmeDay = await factory.CreateGuideAsync(Owner, "Acme, yesterday");
        var globexWeek = await factory.CreateGuideAsync("gina@globex.example", "Globex, 8 days ago");
        var globexMonth = await factory.CreateGuideAsync("gina@globex.example", "Globex, 31 days ago");
        var finance = await factory.CreateFolderAsync(acme, ownerId, "Finance");
        var inFinance = await factory.CreateGuideAsync(Owner, "In Finance, deleted before it", finance.Id);
        var entries = new Dictionary<Guid, DateTime>
        {
            [await factory.TrashGuideAsync(acmeWeek.Id, ownerId)] = DateTime.UtcNow.AddDays(-8),
            [await factory.TrashGuideAsync(acmeDay.Id, ownerId)] = DateTime.UtcNow.AddDays(-1),
            [await factory.TrashGuideAsync(globexWeek.Id, globexOwner)] = DateTime.UtcNow.AddDays(-8),
            [await factory.TrashGuideAsync(globexMonth.Id, globexOwner)] = DateTime.UtcNow.AddDays(-31),
            [await factory.TrashGuideAsync(inFinance.Id, ownerId)] = DateTime.UtcNow.AddDays(-10),
            [await factory.TrashFolderAsync(finance.Id, ownerId)] = DateTime.UtcNow.AddDays(-9),
        };
        foreach (var (entry, deleted) in entries)
        {
            await factory.BackdateAsync(entry, deleted);
        }

        (await factory.PurgeTrashAsync()).Should().Be(4, "Acme keeps 7 days, Globex the server's 30");

        var left = await factory.QueryAsync(db => db.Guides.Select(g => g.Title).ToListAsync(Ct));
        left.Should().BeEquivalentTo("Acme, yesterday", "Globex, 8 days ago");
        (await factory.QueryAsync(db => db.Folders.AnyAsync(f => f.Id == finance.Id, Ct))).Should().BeFalse("the older entry inside it went first, in the same run");
        (await factory.EventsAsync("guide.purged")).Should().HaveCount(3).And.OnlyContain(e => e.Contains("\"reason\":\"retention\""));
        (await factory.PurgeTrashAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Retention_set_to_zero_on_the_server_removes_deleted_guides_at_the_next_purge()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Storage:DeletedGuideRetentionDays"] = "0";
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var guide = await factory.CreateGuideAsync(Owner, uniqueImage: true);
        await factory.TrashGuideAsync(guide.Id, ownerId);

        (await factory.PurgeTrashAsync()).Should().Be(1);
        await factory.SweepImagesAsync(DateTime.UtcNow);
        await factory.SweepImagesAsync(DateTime.UtcNow.AddDays(2));

        (await factory.QueryAsync(db => db.Guides.AnyAsync(Ct))).Should().BeFalse();
        (await factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(guide.ImageKey, Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task Admins_choose_how_long_their_workspace_keeps_deleted_items()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        await factory.AddMemberAsync(workspaceId, "ed@example.com", WorkspaceRole.Editor);
        using var owner = new TestBrowser(factory);
        await owner.SignInAsync(Owner);

        var settings = await owner.OpenAsync("/Workspace/Settings");
        settings.QuerySelector("#trash-retention")!.GetAttribute("placeholder").Should().Be("30");
        await owner.SubmitAsync("#trash form", new Dictionary<string, string?> { ["TrashRetentionDays"] = "7" });
        (await GuideData.QueryAsync(factory, db => db.Workspaces.Where(w => w.Id == workspaceId).Select(w => w.TrashRetentionDays).SingleAsync(Ct))).Should().Be(7);
        (await factory.EventsAsync("workspace.settings_changed")).Should().ContainSingle().Which.Should().Contain("\"trashRetentionDays\":\"7\"");
        (await owner.OpenAsync("/trash")).Body!.TextContent.Should().Contain("stay here for 7 days");

        foreach (var wrong in new[] { "0", "3651", "seven" })
        {
            await owner.OpenAsync("/Workspace/Settings");
            await owner.SubmitAsync("#trash form", new Dictionary<string, string?> { ["TrashRetentionDays"] = wrong });
            await owner.OpenAsync("/Workspace/Settings");
            owner.Messages().Should().Contain("Enter a number of days from 1 to 3650", wrong);
        }

        await owner.OpenAsync("/Workspace/Settings");
        await owner.SubmitAsync("#trash form", new Dictionary<string, string?> { ["TrashRetentionDays"] = string.Empty });
        (await GuideData.QueryAsync(factory, db => db.Workspaces.Where(w => w.Id == workspaceId).Select(w => w.TrashRetentionDays).SingleAsync(Ct))).Should().BeNull("empty means the server's default");

        using var ed = new TestBrowser(factory);
        await ed.SignInAsync("ed@example.com");
        await ed.OpenAsync("/");
        (await ed.PostAsync("/w/acme/settings?handler=Trash", new Dictionary<string, string?> { ["TrashRetentionDays"] = "1" })).StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await GuideData.QueryAsync(factory, db => db.Workspaces.Where(w => w.Id == workspaceId).Select(w => w.TrashRetentionDays).SingleAsync(Ct))).Should().BeNull();
    }

    [Fact]
    public async Task A_long_trash_is_listed_a_page_at_a_time_newest_first()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        var count = TrashService.PageSize + 3;
        var deleted = DateTime.UtcNow.AddDays(-1);
        for (var i = 0; i < count; i++)
        {
            var guide = await factory.CreateGuideAsync(Owner, $"Guide {i:00}");
            // Two entries share each moment, so the order also needs the entry's ID.
            await factory.BackdateAsync(await factory.TrashGuideAsync(guide.Id, ownerId), deleted.AddMinutes(i / 2));
        }

        var first = await factory.WithTrashAsync(t => t.ListAsync(workspaceId, ownerId, WorkspaceRole.Owner, after: null, Ct));
        first.Items.Should().HaveCount(TrashService.PageSize);
        first.Next.Should().NotBeNull();
        var second = await factory.WithTrashAsync(t => t.ListAsync(workspaceId, ownerId, WorkspaceRole.Owner, first.Next, Ct));
        second.Items.Should().HaveCount(3);
        second.Next.Should().BeNull();

        var all = first.Items.Concat(second.Items).ToList();
        all.Select(i => i.EntryId).Should().OnlyHaveUniqueItems().And.HaveCount(count);
        all.Select(i => i.DeletedUtc).Should().BeInDescendingOrder();
        all[0].Name.Should().Be($"Guide {count - 1:00}");

        // The page shows a link to the older ones, and a cursor that makes no sense starts from the newest.
        using var owner = new TestBrowser(factory);
        await owner.SignInAsync(Owner);
        var page = await owner.OpenAsync("/trash");
        var older = page.QuerySelector("a[href*='after=']")!.GetAttribute("href")!;
        (await owner.OpenAsync(older)).QuerySelectorAll("tr[data-trash-entry]").Should().HaveCount(3);
        (await owner.OpenAsync("/trash?after=nonsense")).QuerySelectorAll("tr[data-trash-entry]").Should().HaveCount(TrashService.PageSize);
    }

    [Fact]
    public async Task The_database_refuses_a_deleted_item_without_its_trash_entry()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var guide = await factory.CreateGuideAsync(Owner);

        var hide = () => GuideData.ExecuteAsync(factory, db => db.Guides.Where(g => g.Id == guide.Id).ExecuteUpdateAsync(set => set.SetProperty(g => g.DeletedUtc, DateTime.UtcNow), Ct));

        (await hide.Should().ThrowAsync<SqlException>()).Which.Message.Should().Contain("CK_Guides_TrashEntry");
    }
}
