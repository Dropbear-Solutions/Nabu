using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Workspaces;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// PAG-05 (ADR 0074): admins save any page as a template of the workspace; members see the workspace's templates next
/// to the six built-in ones and start pages from them; admins delete them. A template keeps the page as it was saved and
/// shares its stored files, and never shows a guide to someone who cannot see it. Saving and deleting one is in the
/// workspace's audit log (ADM-04). Its own fixture, so the templates it adds do not show in the built-in template tests.
/// </summary>
public sealed class PageTemplateTests(PageFixture app) : IClassFixture<PageFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ada => app.Browser(GuideFixture.Ada);

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    private TestBrowser Nia => app.Browser(GuideFixture.Nia);

    private TestBrowser Vic => app.Browser(GuideFixture.Vic);

    [Fact]
    public async Task Admins_save_a_page_as_a_workspace_template_members_start_pages_from_it_and_admins_delete_it_PAG_05()
    {
        // Ed's page in the handbook, with a guide only some people can see and an uploaded image.
        var id = (await Ed.CreatePageAsync("Onboarding at Acme", app.Handbook.Id)).Id();
        var heading = await Ed.AddBlockAsync(id, "Heading", new { text = "Your first day" });
        await Ed.AddBlockAsync(id, "Callout", new { html = "<p>Bring your ID.</p>", calloutStyle = "Warning" });
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.Guide.Id });
        await Ed.AddBlockAsync(id, "Guide", new { guideId = app.PayrollGuide.Id });
        var image = await Ed.UploadedAsync(id, await Ed.AddBlockAsync(id, "Image", new { text = "The office" }), GuideData.Screenshot(unique: true), "office.png", "image/png");
        var imageKey = await GuideData.QueryAsync(app.Factory, db => db.PageBlocks.Where(b => b.Id == image.Id()).Select(b => b.FileKey!).SingleAsync(Ct));

        // Only admins save templates.
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/template", new { name = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Ed.HtmlAsync($"/pages/{id}")).Should().NotContain("save-template-dialog");
        var viewer = await Ada.OpenAsync($"/pages/{id}");
        viewer.QuerySelector("#save-page-template").Should().NotBeNull();
        var saved = await Ada.SubmitAsync("#save-template-dialog form", new Dictionary<string, string?> { ["name"] = "Team onboarding", ["description"] = "The first day, with the guides." });
        TestBrowser.Location(saved).Should().Be($"/pages/{id}");
        (await Ada.OpenAsync($"/pages/{id}")).QuerySelector(".alert-success")!.TextContent.Should().Contain("Saved as the template “Team onboarding”.");
        (await Ada.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/template", new { name = new string('x', 101) }).RefusedAsync())
            .Should().Contain("Enter a name of up to 100 characters.");

        // Members see it after the six built-in templates, in the API and in the "New page" dialog.
        var templates = await TemplatesAsync(Nia);
        templates.Select(t => t.GetProperty("key").GetString()).Take(6).Should().Equal("blank", "sop", "onboarding", "training", "runbook", "ticket-response");
        var own = templates.Should().ContainSingle(t => t.GetProperty("workspace").GetBoolean()).Subject;
        (own.GetProperty("name").GetString(), own.GetProperty("description").GetString()).Should().Be(("Team onboarding", "The first day, with the guides."));
        var key = own.GetProperty("key").GetString()!;
        var dialog = await Nia.OpenAsync($"/w/acme?folder={app.Handbook.Id}");
        dialog.QuerySelectorAll("#workspace-page-templates input[name=template]").Select(i => i.GetAttribute("value")).Should().Equal(key);
        dialog.QuerySelector("#manage-page-templates").Should().BeNull("only admins manage templates");
        (await Ada.OpenAsync("/w/acme")).QuerySelector("#manage-page-templates").Should().NotBeNull();

        // Changing the page later does not change the template.
        await Ed.UpdatedBlockAsync(id, heading, new { text = "Day one" });

        // A page from it starts with a copy of the blocks, sharing the stored image; the guide Nia cannot see is left out.
        var made = await Nia.CreatePageAsync(null, app.Handbook.Id, key);
        made.GetProperty("title").GetString().Should().Be("Team onboarding");
        made.Kinds().Should().Equal("Heading", "Callout", "Guide", "Image");
        var blocks = made.GetProperty("blocks").EnumerateArray().ToList();
        blocks[0].GetProperty("text").GetString().Should().Be("Your first day");
        blocks[1].GetProperty("calloutStyle").GetString().Should().Be("Warning");
        blocks[2].GetProperty("guideId").GetGuid().Should().Be(app.Guide.Id);
        var copyKey = await GuideData.QueryAsync(app.Factory, db => db.PageBlocks.Where(b => b.Id == blocks[3].Id()).Select(b => b.FileKey!).SingleAsync(Ct));
        copyKey.Should().Be(imageKey, "templates share stored files rather than copying them");
        (await Nia.FileAsync($"/pages/{made.Id()}/blocks/{blocks[3].Id()}/image")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Ed, who can see the payroll guide, gets it too. Viewers make no pages, from templates or not.
        (await Ed.CreatePageAsync("Ed's onboarding", app.Handbook.Id, key)).Kinds().Should().Equal("Heading", "Callout", "Guide", "Guide", "Image");
        (await Vic.SendJsonAsync(HttpMethod.Post, "/api/v1/pages", new { template = key })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Another workspace cannot use it.
        (await app.Browser(GuideFixture.Mallory).SendJsonAsync(HttpMethod.Post, "/api/v1/pages", new { template = key }).RefusedAsync())
            .Should().Contain("Choose one of the page templates.");

        // ADR 0027: the template keeps the stored image after the pages that showed it are gone.
        await GuideData.ExecuteAsync(app.Factory, db => db.PageBlocks.Where(b => b.FileKey == imageKey).ExecuteDeleteAsync(Ct));
        await app.Factory.SweepImagesAsync(DateTime.UtcNow);
        await app.Factory.SweepImagesAsync(DateTime.UtcNow.AddDays(2));
        (await GuideData.QueryAsync(app.Factory, db => db.Blobs.AnyAsync(b => b.Key == imageKey, Ct))).Should().BeTrue();

        // Admins delete it from the workspace's template page; pages made from it stay as they are.
        (await Ed.GetAsync("/w/acme/templates")).StatusCode.Should().NotBe(HttpStatusCode.OK);
        var manage = await Ada.OpenAsync("/w/acme/templates");
        manage.QuerySelectorAll("#template-table tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Team onboarding");
        var deleted = await Ada.SubmitAsync(Ada.FormNear("form[action*=Delete]", "Team onboarding"));
        deleted.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await Ada.OpenAsync("/w/acme/templates")).QuerySelector("#no-templates").Should().NotBeNull();
        (await TemplatesAsync(Nia)).Should().HaveCount(6);
        (await Nia.GetPageAsync(made.Id())).Kinds().Should().Equal("Heading", "Callout", "Guide");
        (await Nia.SendJsonAsync(HttpMethod.Post, "/api/v1/pages", new { template = key }).RefusedAsync()).Should().Contain("Choose one of the page templates.");
        (await Ada.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/templates/{key}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // ADM-04: saving and deleting it are in Acme's audit log, by Ada, once each (the refused delete is not).
        var ada = await app.Factory.UserIdAsync(GuideFixture.Ada);
        var acme = await app.Factory.WorkspaceIdAsync("Acme");
        var audit = await app.Factory.AuditAsync(Guid.Parse(key));
        audit.Select(a => (a.Action, a.WorkspaceId, a.ActorUserId, a.TargetType)).Should().Equal(
            ("page_template.saved", acme, ada, "PageTemplate"),
            ("page_template.deleted", acme, ada, "PageTemplate"));
        audit[0].Details.Should().Equal(new Dictionary<string, string> { ["pageId"] = id.ToString() });
        var log = await Ada.OpenAsync("/w/acme/audit?action=page_template.deleted");
        log.QuerySelectorAll("#audit-log tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Page template deleted").And.Contain("Team onboarding");
    }

    private static async Task<List<JsonElement>> TemplatesAsync(TestBrowser browser)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, "/api/v1/pages/templates", antiforgery: false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray()];
    }
}
