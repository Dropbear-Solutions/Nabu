using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// LIB-08 (ADR 0031, ADR 0084): the trash through the API, with the Trash page's rules. Deleting answers with the trash
/// entry (a guide when asked with <c>Prefer: return=representation</c>); <c>/api/v1/trash</c> lists, restores and deletes
/// forever what the caller may manage; anyone else gets 404, Guests for the whole trash; entries of pages need the page
/// scopes.
/// </summary>
public sealed class TrashApiTests(SqlServerFixture sql)
{
    private const string Owner = "owner@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Deleted_items_are_listed_restored_and_deleted_forever_through_the_API()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var keep = await factory.CreateGuideAsync(Owner, "Keep me");
        var drop = await factory.CreateGuideAsync(Owner, "Drop me");
        using var owner = new TestBrowser(factory);
        await owner.SignInAsync(Owner);
        var token = await owner.CreateTokenAsync("Cleanup", ["guides:read", "guides:write", "pages:read", "pages:write"]);
        var page = await factory.ApiAsync(token, HttpMethod.Post, "/api/v1/pages", new { title = "Page me" });
        page.StatusCode.Should().Be(HttpStatusCode.Created);
        var pageId = (await page.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();

        // A guide answers 204 as it always has, or its trash entry when asked; pages and folders always answer with it.
        var kept = await DeleteAsync(factory, token, $"/api/v1/guides/{keep.Id}", representation: true);
        kept.StatusCode.Should().Be(HttpStatusCode.OK);
        kept.Headers.GetValues("Preference-Applied").Should().Equal("return=representation");
        var keepEntry = (await kept.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("trashEntryId").GetGuid();
        (await DeleteAsync(factory, token, $"/api/v1/guides/{drop.Id}", representation: false)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var pageDeleted = await factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/pages/{pageId}");
        var pageEntry = (await pageDeleted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("trashEntryId").GetGuid();

        var list = await JsonAsync(await factory.ApiGetAsync(token, "/api/v1/trash"));
        var items = list.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("name").GetString()).Should().Equal("Page me", "Drop me", "Keep me");
        items.Select(i => i.GetProperty("itemType").GetString()).Should().Equal("Page", "Guide", "Guide");
        items[0].GetProperty("id").GetGuid().Should().Be(pageEntry);
        items[2].GetProperty("id").GetGuid().Should().Be(keepEntry);
        items[2].GetProperty("itemId").GetGuid().Should().Be(keep.Id);
        items[2].GetProperty("location").GetProperty("isPersonal").GetBoolean().Should().BeTrue();
        list.GetProperty("retentionDays").GetInt32().Should().Be(30);
        list.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
        (await factory.ApiGetAsync(token, "/api/v1/trash?cursor=not-a-cursor")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var dropEntry = items[1].GetProperty("id").GetGuid();

        // Restoring brings the guide back where it was.
        var restored = await JsonAsync(await factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/trash/{keepEntry}/restore"));
        restored.GetProperty("itemType").GetString().Should().Be("Guide");
        restored.GetProperty("itemId").GetGuid().Should().Be(keep.Id);
        restored.GetProperty("name").GetString().Should().Be("Keep me");
        restored.GetProperty("movedToPersonalSpace").GetBoolean().Should().BeFalse();
        (await factory.GuideRowAsync(keep.Id)).DeletedUtc.Should().BeNull();
        (await factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/trash/{keepEntry}/restore")).StatusCode.Should().Be(HttpStatusCode.NotFound, "it is no longer in the trash");

        // Deleting forever removes it for good.
        (await factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/trash/{dropEntry}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await factory.QueryAsync(db => db.Guides.AnyAsync(g => g.Id == drop.Id, Ct))).Should().BeFalse();
        (await factory.ApiAsync(token, HttpMethod.Delete, $"/api/v1/trash/{dropEntry}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await factory.EventsAsync("guide.restored")).Should().ContainSingle();
        (await factory.EventsAsync("guide.purged")).Should().ContainSingle().Which.Should().Contain("\"reason\":\"manual\"");

        // SEC-08 (ADR 0084): without the page scopes, entries of pages are neither listed nor touched.
        var guidesOnly = await owner.CreateTokenAsync("Guides only", ["guides:read", "guides:write"]);
        (await JsonAsync(await factory.ApiGetAsync(guidesOnly, "/api/v1/trash"))).GetProperty("items").GetArrayLength().Should().Be(0);
        var refused = await factory.ApiAsync(guidesOnly, HttpMethod.Post, $"/api/v1/trash/{pageEntry}/restore");
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refused.Headers.WwwAuthenticate.ToString().Should().Contain("scope=\"pages:write\"");
        (await factory.ApiAsync(guidesOnly, HttpMethod.Delete, $"/api/v1/trash/{pageEntry}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var readOnly = await owner.CreateTokenAsync("Read only", ["guides:read", "pages:read"]);
        (await factory.ApiAsync(readOnly, HttpMethod.Post, $"/api/v1/trash/{pageEntry}/restore")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "restoring needs guides:write");

        var pageBack = await JsonAsync(await factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/trash/{pageEntry}/restore"));
        pageBack.GetProperty("itemType").GetString().Should().Be("Page");
        (await factory.ApiGetAsync(token, $"/api/v1/pages/{pageId}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Only_those_who_may_manage_an_item_reach_its_entry_and_Guests_have_no_trash()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync(Owner, "Acme");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");
        await factory.AddMemberAsync(workspaceId, "vic@example.com", WorkspaceRole.Viewer);
        await factory.AddMemberAsync(workspaceId, "gus@example.com", WorkspaceRole.Guest);
        var guide = await factory.CreateGuideAsync(Owner, "The owner's guide");
        var entry = await factory.TrashGuideAsync(guide.Id, ownerId);

        // A Viewer manages nothing: the entry is not listed, and restoring or deleting it is "not found".
        using var vic = new TestBrowser(factory);
        await vic.SignInAsync("vic@example.com");
        var vicToken = await vic.CreateTokenAsync("Vic's script", ["guides:read", "guides:write", "pages:read", "pages:write"]);
        (await JsonAsync(await factory.ApiGetAsync(vicToken, "/api/v1/trash"))).GetProperty("items").GetArrayLength().Should().Be(0);
        (await factory.ApiAsync(vicToken, HttpMethod.Post, $"/api/v1/trash/{entry}/restore")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await factory.ApiAsync(vicToken, HttpMethod.Delete, $"/api/v1/trash/{entry}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await vic.SendJsonAsync(HttpMethod.Post, $"/api/v1/trash/{entry}/restore")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the cookie has the same rules");

        // USR-07: a Guest has no trash, through the API or the page's handlers.
        using var gus = new TestBrowser(factory);
        await gus.SignInAsync("gus@example.com");
        (await gus.SendJsonAsync(HttpMethod.Get, "/api/v1/trash")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await gus.SendJsonAsync(HttpMethod.Post, $"/api/v1/trash/{entry}/restore")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await gus.SendJsonAsync(HttpMethod.Delete, $"/api/v1/trash/{entry}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await factory.GuideRowAsync(guide.Id)).DeletedUtc.Should().NotBeNull("nobody but the owner restored it");

        // Another workspace's caller cannot reach it either, whatever they may do in their own.
        await factory.CreateOwnerOfNewWorkspaceAsync("gil@example.com", "Globex");
        using var gil = new TestBrowser(factory);
        await gil.SignInAsync("gil@example.com");
        (await gil.SendJsonAsync(HttpMethod.Post, $"/api/v1/trash/{entry}/restore")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await factory.QueryAsync(db => db.TrashEntries.CountAsync(Ct))).Should().Be(1);
    }

    private static async Task<HttpResponseMessage> DeleteAsync(NabuAppFactory factory, string token, string url, bool representation)
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = TestBrowser.BaseAddress, AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(url, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (representation)
        {
            request.Headers.Add("Prefer", "return=representation");
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }
}
