using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Notifications;
using Nabu.IntegrationTests.Workspaces;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// COL-05 (ADR 0041): a guide's owner, or a workspace owner or admin, gives the guide to an active editor or above. A
/// guide in the previous owner's personal space moves to the new owner's; the previous owner keeps Edit (unless they
/// are an owner or admin); the transfer is audited and the new owner is told.
/// </summary>
public sealed class OwnershipTransferTests(NotificationFixture app) : IClassFixture<NotificationFixture>
{
    private const string Refusal = "The new owner must be an active editor, admin or owner of this workspace.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_editor_gives_a_guide_in_their_personal_space_to_an_editor_who_finds_it_in_theirs()
    {
        var (ed, edBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ed.give@example.com", WorkspaceRole.Editor);
        var eve = await app.Factory.AddMemberAsync(app.AcmeId, "eve.give@example.com", WorkspaceRole.Editor);
        await app.Factory.CreateGuideAsync("ed.give@example.com", "Ed's first guide");
        var personal = (await app.Factory.PersonalSpaceAsync(app.AcmeId, ed))!;
        var drafts = await app.Factory.CreateFolderAsync(app.AcmeId, ed, "Drafts", personal);
        var guide = await app.Factory.CreateGuideAsync("ed.give@example.com", "Ed's expenses", drafts.Id);
        await app.Factory.ShareAsync(guide.Id, "eve.give@example.com", SharePermission.Edit);

        var response = await edBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/owner", new { userId = eve });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("owner").GetProperty("id").GetGuid().Should().Be(eve);
        body.GetProperty("owner").GetProperty("displayName").GetString().Should().Be("eve.give");
        body.GetProperty("moved").GetBoolean().Should().BeTrue();
        body.GetProperty("previousOwnerLevel").GetString().Should().Be("Edit");

        // From a folder in Ed's personal space to the top of Eve's: Ed keeps Edit, Eve manages it as its owner.
        var row = await app.Factory.GuideRowAsync(guide.Id);
        row.OwnerId.Should().Be(eve);
        row.FolderId.Should().Be((await app.Factory.PersonalSpaceAsync(app.AcmeId, eve))!.Id);
        (await app.Factory.LevelAsync(ed, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.Edit);
        (await app.Factory.LevelAsync(eve, ItemRef.Guide(guide.Id))).Should().Be(AccessLevel.Manage);
        (await GrantsAsync(guide.Id)).Should().BeEquivalentTo(new Dictionary<Guid, AccessLevel> { [ed] = AccessLevel.Edit }, "the new owner needs no grant of her own");

        // Audited, with the move and the access that came with it.
        var audit = await app.Factory.AuditAsync(guide.Id);
        var transferred = audit.Should().ContainSingle(a => a.Action == "item.ownership_transferred").Subject;
        transferred.ActorUserId.Should().Be(ed);
        transferred.WorkspaceId.Should().Be(app.AcmeId);
        transferred.TargetType.Should().Be("Guide");
        transferred.Details.Should().BeEquivalentTo(new Dictionary<string, string> { ["previousOwnerId"] = ed.ToString(), ["newOwnerId"] = eve.ToString() });
        audit.Select(a => a.Action).Should().Contain(["guide.moved", "access.granted", "access.removed"]);

        // Eve is told, at once by email (the default); Ed did it, so he is told nothing.
        (await app.Factory.NotificationsOfAsync(eve)).Should().ContainSingle(n => n.Type == NotificationTypes.OwnershipTransferred && n.ItemId == guide.Id && n.ActorUserId == ed);
        (await app.Factory.NotificationsOfAsync(ed)).Should().BeEmpty();
        var email = app.Factory.Outbox.To("eve.give@example.com");
        email.Subject.Should().Be("ed.give made you the owner of “Ed's expenses”");
        email.TextBody.Should().Contain($"Open the guide: https://nabu.test/guides/{guide.Id}").And.Contain("Manage notifications: https://nabu.test/Account/Notifications");
    }

    [Fact]
    public async Task An_admin_gives_away_a_guide_in_a_shared_folder_which_stays_where_it_is()
    {
        var (ada, adaBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ada.give@example.com", WorkspaceRole.Admin);
        var ed = await app.Factory.AddMemberAsync(app.AcmeId, "ed.shared@example.com", WorkspaceRole.Editor);
        var eve = await app.Factory.AddMemberAsync(app.AcmeId, "eve.shared@example.com", WorkspaceRole.Editor);
        var folder = await app.Factory.CreateFolderAsync(app.AcmeId, app.OwnerId, "Team guides");
        var guide = await app.Factory.CreateGuideAsync("ed.shared@example.com", "Team guide", folder.Id);

        var response = await adaBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/owner", new { userId = eve });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("moved").GetBoolean().Should().BeFalse();
        var row = await app.Factory.GuideRowAsync(guide.Id);
        (row.OwnerId, row.FolderId).Should().Be((eve, folder.Id));
        (await GrantsAsync(guide.Id)).Should().BeEquivalentTo(new Dictionary<Guid, AccessLevel> { [ed] = AccessLevel.Edit });
        await app.Factory.RunJobsAsync();
        (await app.Factory.NotificationsOfAsync(ed)).Should().ContainSingle(n => n.Type == NotificationTypes.AccessGranted && n.ActorUserId == ada, "Ed learns he can still edit it");
        (await app.Factory.NotificationsOfAsync(eve)).Should().ContainSingle(n => n.Type == NotificationTypes.OwnershipTransferred && n.ActorUserId == ada);
        (await app.Factory.EventsAsync("guide.moved")).Should().NotContain(e => e.Contains(guide.Id.ToString(), StringComparison.Ordinal));

        // An owner or admin who gives their own guide away keeps no grant: they manage everything anyway.
        var adas = await app.Factory.CreateGuideAsync("ada.give@example.com", "Ada's guide", folder.Id);
        var back = await adaBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{adas.Id}/owner", new { userId = eve });
        back.StatusCode.Should().Be(HttpStatusCode.OK);
        (await back.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("previousOwnerLevel").ValueKind.Should().Be(JsonValueKind.Null);
        (await GrantsAsync(adas.Id)).Should().BeEmpty();
        (await app.Factory.LevelAsync(ada, ItemRef.Guide(adas.Id))).Should().Be(AccessLevel.Manage);
    }

    [Fact]
    public async Task Only_the_owner_and_workspace_owners_and_admins_may_transfer_and_only_to_an_active_editor_or_above()
    {
        var (ed, edBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ed.rules@example.com", WorkspaceRole.Editor);
        var (mo, moBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "mo.rules@example.com", WorkspaceRole.Editor);
        var eve = await app.Factory.AddMemberAsync(app.AcmeId, "eve.rules@example.com", WorkspaceRole.Editor);
        var vic = await app.Factory.AddMemberAsync(app.AcmeId, "vic.rules@example.com", WorkspaceRole.Viewer);
        var gus = await app.Factory.AddMemberAsync(app.AcmeId, "gus.rules@example.com", WorkspaceRole.Guest);
        var dee = await app.Factory.AddMemberAsync(app.AcmeId, "dee.rules@example.com", WorkspaceRole.Editor);
        var key = await app.Factory.ApiKeyAccountAsync(app.AcmeId, app.OwnerId, "Rules importer");
        var outsider = await app.Factory.CreateOwnerOfNewWorkspaceAsync("out.rules@globex.example", "Globex Rules");
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<MemberDeactivationService>().DeactivateAsync(app.AcmeId, app.OwnerId, dee, app.OwnerId, Ct)).Succeeded.Should().BeTrue();
        }

        var guide = await app.Factory.CreateGuideAsync("ed.rules@example.com", "Ed's rules");
        await app.Factory.GrantAsync(app.AcmeId, ItemRef.Guide(guide.Id), mo, AccessLevel.Manage, ed);
        var before = await app.Factory.GuideRowAsync(guide.Id);

        // Managing a guide is not owning it.
        var forbidden = await moBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/owner", new { userId = mo });
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await forbidden.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString().Should().Be("Only the guide's owner or a workspace owner or admin can transfer it.");
        (await moBrowser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}/owner/candidates", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // A Viewer, a Guest, an API key, someone deactivated, someone from another workspace, nobody: refused.
        foreach (var userId in new[] { vic, gus, key, dee, outsider, Guid.NewGuid() })
        {
            var refused = await edBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/owner", new { userId });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("userId")[0].GetString().Should().Be(Refusal);
        }

        (await edBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/owner", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Giving it to its owner changes nothing.
        (await edBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/owner", new { userId = ed })).StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await app.Factory.GuideRowAsync(guide.Id);
        (after.OwnerId, after.FolderId).Should().Be((before.OwnerId, before.FolderId));
        (await app.Factory.EventsAsync("item.ownership_transferred")).Should().NotContain(e => e.Contains(guide.Id.ToString(), StringComparison.Ordinal));

        // The people it could be given to: active editors and above, never its owner, a Viewer, a Guest or an API key.
        var candidates = await edBrowser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}/owner/candidates?q=rules", antiforgery: false);
        candidates.StatusCode.Should().Be(HttpStatusCode.OK);
        (await candidates.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().Select(c => c.GetProperty("userId").GetGuid())
            .Should().BeEquivalentTo([mo, eve]);
    }

    [Fact]
    public async Task The_share_dialog_offers_the_transfer_to_the_owner_and_to_admins_only()
    {
        var (ed, edBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ed.dialog@example.com", WorkspaceRole.Editor);
        var (mo, moBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "mo.dialog@example.com", WorkspaceRole.Editor);
        var guide = await app.Factory.CreateGuideAsync("ed.dialog@example.com", "Dialog guide");
        await app.Factory.GrantAsync(app.AcmeId, ItemRef.Guide(guide.Id), mo, AccessLevel.Manage, ed);

        foreach (var (browser, offered) in new[] { (edBrowser, true), (app.Owner, true), (moBrowser, false) })
        {
            var page = await browser.OpenAsync($"/guides/{guide.Id}");
            page.QuerySelector("#share-dialog")!.GetAttribute("data-can-transfer").Should().Be(offered ? "true" : "false");
            (page.QuerySelector("#share-owner-panel") is not null).Should().Be(offered);
            page.QuerySelectorAll("script[src*='/js/pages/guide-owner.']").Should().HaveCount(offered ? 1 : 0);
        }
    }

    private Task<Dictionary<Guid, AccessLevel>> GrantsAsync(Guid guideId) =>
        app.Factory.QueryAsync(db => db.Grants.AsNoTracking()
            .Where(g => g.ItemType == ItemType.Guide && g.ItemId == guideId && g.PrincipalType == PrincipalType.User)
            .ToDictionaryAsync(g => g.PrincipalId, g => g.Level, Ct));
}
