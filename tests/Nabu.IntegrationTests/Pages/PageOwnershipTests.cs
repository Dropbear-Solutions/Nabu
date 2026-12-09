using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Notifications;
using Nabu.IntegrationTests.Workspaces;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// COL-05 for pages (ADR 0074, as ADR 0041 for guides): a page's owner, or a workspace owner or admin, gives the page
/// to an active editor or above, through the guides' code and share dialog. A page in the previous owner's personal
/// space moves to the new owner's; the previous owner keeps Edit; the transfer is audited and the new owner is told.
/// </summary>
public sealed class PageOwnershipTests(NotificationFixture app) : IClassFixture<NotificationFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_editor_gives_a_page_in_their_personal_space_to_an_editor_who_finds_it_in_theirs_COL_05()
    {
        var (ed, edBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ed.page@example.com", WorkspaceRole.Editor);
        var eve = await app.Factory.AddMemberAsync(app.AcmeId, "eve.page@example.com", WorkspaceRole.Editor);
        await edBrowser.CreatePageAsync("Ed's first page");
        var personal = (await app.Factory.PersonalSpaceAsync(app.AcmeId, ed))!;
        var drafts = await app.Factory.CreateFolderAsync(app.AcmeId, ed, "Page drafts", personal);
        var id = (await edBrowser.CreatePageAsync("Ed's onboarding", drafts.Id)).Id();

        var response = await edBrowser.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/owner", new { userId = eve });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        (body.GetProperty("owner").GetProperty("id").GetGuid(), body.GetProperty("moved").GetBoolean(), body.GetProperty("previousOwnerLevel").GetString()).Should().Be((eve, true, "Edit"));
        var row = await GuideData.QueryAsync(app.Factory, db => db.Pages.AsNoTracking().SingleAsync(p => p.Id == id, Ct));
        (row.OwnerId, row.FolderId).Should().Be((eve, (await app.Factory.PersonalSpaceAsync(app.AcmeId, eve))!.Id));
        (await app.Factory.LevelAsync(ed, ItemRef.Page(id))).Should().Be(AccessLevel.Edit);
        (await app.Factory.LevelAsync(eve, ItemRef.Page(id))).Should().Be(AccessLevel.Manage);

        var audit = await app.Factory.AuditAsync(id);
        var transferred = audit.Should().ContainSingle(a => a.Action == "item.ownership_transferred").Subject;
        (transferred.ActorUserId, transferred.TargetType).Should().Be((ed, "Page"));
        audit.Select(a => a.Action).Should().Contain(["page.moved", "access.granted"]);

        (await app.Factory.NotificationsOfAsync(eve)).Should().ContainSingle(n => n.Type == NotificationTypes.OwnershipTransferred && n.ItemId == id && n.ItemType == ItemType.Page);
        var email = app.Factory.Outbox.To("eve.page@example.com");
        email.Subject.Should().Be("ed.page made you the owner of “Ed's onboarding”");
        email.TextBody.Should().Contain($"Open the page: https://nabu.test/pages/{id}");
    }

    [Fact]
    public async Task Only_the_owner_and_admins_transfer_a_page_and_only_to_an_editor_or_above_from_the_share_dialog_COL_05()
    {
        var (ed, edBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ed.pagerules@example.com", WorkspaceRole.Editor);
        var (mo, moBrowser) = await app.Factory.SignedInMemberAsync(app.AcmeId, "mo.pagerules@example.com", WorkspaceRole.Editor);
        var vic = await app.Factory.AddMemberAsync(app.AcmeId, "vic.pagerules@example.com", WorkspaceRole.Viewer);
        var folder = await app.Factory.CreateFolderAsync(app.AcmeId, app.OwnerId, "Team pages");
        var id = (await edBrowser.CreatePageAsync("Team rota", folder.Id)).Id();
        await app.Factory.GrantAsync(app.AcmeId, ItemRef.Page(id), mo, AccessLevel.Manage, ed);
        var url = $"/api/v1/pages/{id}/owner";

        var forbidden = await moBrowser.SendJsonAsync(HttpMethod.Post, url, new { userId = mo });
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await forbidden.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString().Should().Be("Only the page's owner or a workspace owner or admin can transfer it.");
        (await moBrowser.SendJsonAsync(HttpMethod.Get, $"{url}/candidates", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await edBrowser.SendJsonAsync(HttpMethod.Post, url, new { userId = vic }).RefusedAsync()).Should().Contain("The new owner must be an active editor, admin or owner of this workspace.");
        var candidates = await edBrowser.SendJsonAsync(HttpMethod.Get, $"{url}/candidates?q=pagerules", antiforgery: false);
        (await candidates.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().Select(c => c.GetProperty("userId").GetGuid()).Should().BeEquivalentTo([mo]);

        // The page's share dialog is the guides': the owner and admins get the transfer, someone who only manages does not.
        foreach (var (browser, offered) in new[] { (edBrowser, true), (app.Owner, true), (moBrowser, false) })
        {
            var viewer = await browser.OpenAsync($"/pages/{id}");
            var dialog = viewer.QuerySelector("#share-dialog")!;
            (dialog.GetAttribute("data-url"), dialog.GetAttribute("data-item-type"), dialog.GetAttribute("data-can-transfer")).Should().Be(($"/api/v1/pages/{id}", "Page", offered ? "true" : "false"));
            (viewer.QuerySelector("#share-owner-panel") is not null).Should().Be(offered);
            viewer.QuerySelectorAll("script[src*='/js/pages/guide-owner.']").Should().HaveCount(offered ? 1 : 0);
        }

        // An admin gives it away; it stays in its shared folder and Ed keeps Edit.
        var given = await app.Owner.SendJsonAsync(HttpMethod.Post, url, new { userId = mo });
        given.StatusCode.Should().Be(HttpStatusCode.OK);
        (await given.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("moved").GetBoolean().Should().BeFalse();
        (await GuideData.QueryAsync(app.Factory, db => db.Pages.Where(p => p.Id == id).Select(p => new { p.OwnerId, p.FolderId }).SingleAsync(Ct))).Should().Be(new { OwnerId = mo, FolderId = folder.Id });
        (await app.Factory.LevelAsync(ed, ItemRef.Page(id))).Should().Be(AccessLevel.Edit);
    }
}
