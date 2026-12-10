using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.Web.Workspaces;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// SEC-15 for pages (ADR 0059): a person from another workspace, and a member who cannot see the page, get 404 for the
/// page, its blocks and its files, whether they use the browser (cookie) or the API (bearer token), and nothing
/// changes. Every route with a <c>{pageId}</c> must be listed in <see cref="RouteBodies"/>; a test fails when a new one
/// is not.
/// </summary>
public sealed class PageIdorTests(PageFixture app) : IClassFixture<PageFixture>
{
    private const string Stale = "AAAAAAAAB9E=";

    /// <summary>Every page route, with a request body a legitimate caller could send.</summary>
    private static readonly Dictionary<string, Func<object?>> RouteBodies = new()
    {
        ["GET /api/v1/pages/{pageId}"] = () => null,
        ["PATCH /api/v1/pages/{pageId}"] = () => new { rowVersion = Stale, title = "Taken over" },
        ["DELETE /api/v1/pages/{pageId}"] = () => null,
        ["POST /api/v1/pages/{pageId}/blocks"] = () => new { kind = "Text", html = "<p>pwned</p>" },
        ["PUT /api/v1/pages/{pageId}/blocks/order"] = () => new { blockIds = Array.Empty<Guid>() },
        ["PATCH /api/v1/pages/{pageId}/blocks/{blockId}"] = () => new { rowVersion = Stale, html = "<p>pwned</p>", text = "pwned" },
        ["DELETE /api/v1/pages/{pageId}/blocks/{blockId}"] = () => null,
        ["POST /api/v1/pages/{pageId}/blocks/{blockId}/file"] = () => new UploadBody(GuideData.Screenshot(), Stale),
        ["GET /pages/{pageId}"] = () => null,
        ["GET /pages/{pageId}/edit"] = () => null,
        ["GET /pages/{pageId}/blocks/{blockId}/image"] = () => null,
        ["GET /pages/{pageId}/blocks/{blockId}/video"] = () => null,
        ["GET /pages/{pageId}/blocks/{blockId}/file"] = () => null,

        // PAG-03 (ADR 0074): the versions a guide block can be pinned to, and the screenshots of a pinned version.
        ["GET /api/v1/pages/{pageId}/guides/{guideId}/versions"] = () => null,
        ["GET /pages/{pageId}/blocks/{blockId}/rows/{rowId}/image"] = () => null,

        // PAG-05 (ADR 0074): an admin saves the page as a template of the workspace.
        ["POST /api/v1/pages/{pageId}/template"] = () => new { name = "Stolen", description = "pwned" },

        // ADR 0074: tags (LIB-04), favourites (LIB-07), moving (LIB-03) and access on the page (USR-05, USR-06).
        ["PUT /api/v1/pages/{pageId}/tags"] = () => new { tags = new[] { "pwned" } },
        ["PUT /api/v1/pages/{pageId}/favourite"] = () => null,
        ["DELETE /api/v1/pages/{pageId}/favourite"] = () => null,
        ["PUT /api/v1/pages/{pageId}/folder"] = () => new { folderId = Guid.NewGuid() },
        ["GET /api/v1/pages/{pageId}/access"] = () => null,
        ["GET /api/v1/pages/{pageId}/access/candidates"] = () => null,
        ["PUT /api/v1/pages/{pageId}/access/users/{userId}"] = () => new { level = "Manage" },
        ["DELETE /api/v1/pages/{pageId}/access/users/{userId}"] = () => null,
        ["PUT /api/v1/pages/{pageId}/access/teams/{teamId}"] = () => new { level = "Manage" },
        ["DELETE /api/v1/pages/{pageId}/access/teams/{teamId}"] = () => null,

        // EDT-12 (ADR 0074): versions.
        ["GET /api/v1/pages/{pageId}/versions"] = () => null,
        ["POST /api/v1/pages/{pageId}/versions"] = () => new { name = "pwned" },
        ["GET /api/v1/pages/{pageId}/versions/{number}"] = () => null,
        ["GET /api/v1/pages/{pageId}/versions/{number}/diff"] = () => null,
        ["PATCH /api/v1/pages/{pageId}/versions/{number}"] = () => new { name = "pwned" },
        ["POST /api/v1/pages/{pageId}/versions/{number}/restore"] = () => null,
        ["GET /pages/{pageId}/versions/{number}/blocks/{blockId}/image"] = () => null,

        // COL-04 (ADR 0074): reviews.
        ["GET /api/v1/pages/{pageId}/reviews/current"] = () => null,
        ["GET /api/v1/pages/{pageId}/reviews/candidates"] = () => null,
        ["POST /api/v1/pages/{pageId}/reviews"] = () => new { reviewerIds = new[] { Guid.NewGuid() }, message = "pwned" },
        ["POST /api/v1/pages/{pageId}/reviews/{reviewId}/approve"] = () => new { comment = "pwned" },
        ["POST /api/v1/pages/{pageId}/reviews/{reviewId}/request-changes"] = () => new { comment = "pwned" },
        ["POST /api/v1/pages/{pageId}/reviews/{reviewId}/withdraw"] = () => null,

        // COL-01 to COL-03 (ADR 0074): comments.
        ["GET /api/v1/pages/{pageId}/comments"] = () => null,
        ["POST /api/v1/pages/{pageId}/comments"] = () => new { body = "pwned" },
        ["GET /api/v1/pages/{pageId}/comments/mention-candidates"] = () => null,
        ["PATCH /api/v1/pages/{pageId}/comments/{commentId}"] = () => new { body = "pwned" },
        ["DELETE /api/v1/pages/{pageId}/comments/{commentId}"] = () => null,
        ["POST /api/v1/pages/{pageId}/comments/{commentId}/resolve"] = () => null,
        ["POST /api/v1/pages/{pageId}/comments/{commentId}/reopen"] = () => null,

        // COL-05 (ADR 0074): ownership.
        ["POST /api/v1/pages/{pageId}/owner"] = () => new OwnerBody(),
        ["GET /api/v1/pages/{pageId}/owner/candidates"] = () => null,

        // SHR-02 (ADR 0074): the share link.
        ["GET /api/v1/pages/{pageId}/link"] = () => null,
        ["PUT /api/v1/pages/{pageId}/link"] = () => new { access = "Anyone" },
        ["DELETE /api/v1/pages/{pageId}/link"] = () => null,

        // ADR 0074: exports.
        ["POST /api/v1/pages/{pageId}/exports"] = () => new { format = "Html" },
        ["GET /api/v1/pages/{pageId}/exports/{exportId}"] = () => null,
        ["GET /api/v1/pages/{pageId}/exports/{exportId}/file"] = () => null,

        // ANL-01 and ANL-02 (ADR 0074): how often the page is read, and by whom.
        ["GET /api/v1/pages/{pageId}/analytics"] = () => null,
        ["GET /pages/{pageId}/analytics"] = () => null,
    };

    public static TheoryData<string> Routes => [.. RouteBodies.Keys];

    /// <summary>Routes of the API, which also accepts bearer tokens.</summary>
    public static TheoryData<string> ApiRoutes => [.. RouteBodies.Keys.Where(IsApi)];

    /// <summary>Routes for pages and their files, which only the browser's sign-in cookie opens.</summary>
    public static TheoryData<string> BrowserRoutes => [.. RouteBodies.Keys.Where(r => !IsApi(r))];

    [Fact]
    public void Every_route_that_takes_a_page_id_is_covered_and_requires_a_page_policy()
    {
        var pagePolicies = new[] { Policies.PageView, Policies.PageComment, Policies.PageEdit, Policies.PageManage };
        var endpoints = app.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.Parameters.Any(p => p.Name == "pageId"))
            .ToList();

        endpoints.Should().NotBeEmpty();
        foreach (var endpoint in endpoints)
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
            var template = "/" + endpoint.RoutePattern.RawText!.Trim('/').Replace(":guid}", "}", StringComparison.Ordinal).Replace(":int}", "}", StringComparison.Ordinal);
            foreach (var method in methods)
            {
                RouteBodies.Should().ContainKey($"{method} {template}", "every page route needs a cross-workspace test");
            }

            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy)
                .Should().Contain(p => pagePolicies.Contains(p), $"{endpoint.DisplayName} must check the page permission");
        }
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Another_workspace_gets_404_in_the_browser(string route)
    {
        (await SendAsCookieAsync(GuideFixture.Mallory, route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertUnchangedAsync();
    }

    [Theory]
    [MemberData(nameof(ApiRoutes))]
    public async Task Another_workspace_gets_404_through_the_api(string route)
    {
        using var client = await app.BearerAsync(GuideFixture.Mallory);
        (await SendAsync(client, route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertUnchangedAsync();
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_member_who_cannot_see_the_page_gets_404(string route)
    {
        // Ed's page is in his personal space: Nia (an Editor) and Vic (a Viewer) cannot see it.
        foreach (var person in new[] { GuideFixture.Nia, GuideFixture.Vic })
        {
            (await SendAsCookieAsync(person, route)).StatusCode.Should().Be(HttpStatusCode.NotFound, person);
        }

        if (IsApi(route))
        {
            using var client = await app.BearerAsync(GuideFixture.Nia);
            (await SendAsync(client, route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await AssertUnchangedAsync();
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Anonymous_callers_get_401_from_the_api_and_the_sign_in_page_otherwise(string route)
    {
        using var anonymous = new TestBrowser(app.Factory);
        using var request = await RequestAsync(route, app.Page.Id);

        var response = await anonymous.Client.SendAsync(request, TestContext.Current.CancellationToken);

        if (IsApi(route))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.Redirect);
            TestBrowser.Location(response).Should().StartWith("/Account/Login");
        }
    }

    [Theory]
    [MemberData(nameof(BrowserRoutes))]
    public async Task Bearer_tokens_do_not_open_pages_even_for_people_with_access(string route)
    {
        using var client = await app.BearerAsync(GuideFixture.Ed);

        var response = await SendAsync(client, route);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect, "outside /api only the sign-in cookie counts");
        TestBrowser.Location(response).Should().StartWith("/Account/Login");
    }

    [Fact]
    public async Task The_owner_reaches_every_route_of_the_page()
    {
        foreach (var route in new[] { "GET /api/v1/pages/{pageId}", "GET /pages/{pageId}", "GET /pages/{pageId}/edit" })
        {
            (await SendAsCookieAsync(GuideFixture.Ed, route)).StatusCode.Should().Be(HttpStatusCode.OK, route);
        }

        // PAG-02 (ADR 0080): the addresses of the page's files redirect to signed URLs that open for the owner.
        foreach (var route in new[] { "GET /pages/{pageId}/blocks/{blockId}/image", "GET /pages/{pageId}/blocks/{blockId}/video", "GET /pages/{pageId}/blocks/{blockId}/file" })
        {
            var redirect = await SendAsCookieAsync(GuideFixture.Ed, route);
            redirect.StatusCode.Should().Be(HttpStatusCode.Redirect, route);
            TestBrowser.Location(redirect).Should().StartWith("/media/", route);
            (await app.Browser(GuideFixture.Ed).GetAsync(TestBrowser.Location(redirect))).StatusCode.Should().Be(HttpStatusCode.OK, route);
        }
    }

    [Fact]
    public async Task A_block_of_another_page_is_not_found_on_this_one()
    {
        // Ed can edit both pages; a block is still only reached through its own page.
        var ed = app.Browser(GuideFixture.Ed);
        var other = (await ed.CreatePageAsync("Other page")).Id();
        var stranger = await ed.AddBlockAsync(other, "Text", new { html = "<p>Mine</p>" });

        (await ed.UpdateBlockAsync(app.Page.Id, stranger, new { html = "<p>pwned</p>" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/pages/{app.Page.Id}/blocks/{stranger.Id()}?rowVersion={Uri.EscapeDataString(stranger.GetProperty("rowVersion").GetString()!)}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{other}/blocks", new { kind = "Text", afterBlockId = app.Page.TextId }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ed.GetAsync($"/pages/{other}/blocks/{app.Page.ImageId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ed.GetPageAsync(other)).GetProperty("blocks")[0].GetProperty("html").GetString().Should().Be("<p>Mine</p>");
        await AssertUnchangedAsync();
    }

    [Fact]
    public async Task A_page_in_another_workspace_looks_exactly_like_a_page_that_does_not_exist()
    {
        var mallory = app.Browser(GuideFixture.Mallory);
        var hidden = await mallory.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{app.Page.Id}", antiforgery: false);
        var missing = await mallory.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{Guid.NewGuid()}", antiforgery: false);

        hidden.StatusCode.Should().Be(missing.StatusCode);
        var hiddenBody = await hidden.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken);
        var missingBody = await missing.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken);
        hiddenBody.GetProperty("title").GetString().Should().Be(missingBody.GetProperty("title").GetString());
        hiddenBody.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(missingBody.EnumerateObject().Select(p => p.Name));

        // Nor is it listed, and switching into the workspace is refused.
        var list = await mallory.SendJsonAsync(HttpMethod.Get, "/api/v1/pages", antiforgery: false);
        (await list.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().NotContain(app.Page.Id.ToString());
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        (await mallory.SendJsonAsync(HttpMethod.Get, "/api/v1/pages", headers: new Dictionary<string, string> { [CurrentWorkspace.HeaderName] = acme.ToString() }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Another_workspace_cannot_move_the_page_to_the_trash_from_the_viewer()
    {
        var mallory = app.Browser(GuideFixture.Mallory);
        await mallory.OpenAsync("/");
        var response = await mallory.PostAsync($"/pages/{app.Page.Id}?handler=Trash", new Dictionary<string, string?>());

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertUnchangedAsync();
    }

    private async Task<HttpResponseMessage> SendAsCookieAsync(string person, string route)
    {
        var browser = app.Browser(person);
        using var request = await RequestAsync(route, app.Page.Id);
        request.Headers.Add("RequestVerificationToken", await browser.AntiforgeryTokenAsync());
        return await browser.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, string route)
    {
        using var request = await RequestAsync(route, app.Page.Id);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>The request a legitimate caller would send: JSON, or a multipart upload; each file route names a block of its kind.</summary>
    private async Task<HttpRequestMessage> RequestAsync(string route, Guid pageId)
    {
        var parts = route.Split(' ', 2);
        var block = parts[1].EndsWith("/video", StringComparison.Ordinal) ? app.Page.VideoId
            : parts[1].EndsWith("/file", StringComparison.Ordinal) && !IsApi(route) ? app.Page.FileId
            : app.Page.ImageId;
        if (parts[1].Contains("/rows/", StringComparison.Ordinal))
        {
            block = app.Page.GuideBlockId;
        }

        var path = parts[1].Replace("{pageId}", pageId.ToString(), StringComparison.Ordinal).Replace("{blockId}", block.ToString(), StringComparison.Ordinal)
            .Replace("{guideId}", app.Guide.Id.ToString(), StringComparison.Ordinal).Replace("{rowId}", app.Guide.ImageStepId.ToString(), StringComparison.Ordinal)
            .Replace("{userId}", Guid.NewGuid().ToString(), StringComparison.Ordinal).Replace("{teamId}", Guid.NewGuid().ToString(), StringComparison.Ordinal)
            .Replace("{number}", "1", StringComparison.Ordinal).Replace("{reviewId}", Guid.NewGuid().ToString(), StringComparison.Ordinal)
            .Replace("{commentId}", Guid.NewGuid().ToString(), StringComparison.Ordinal).Replace("{exportId}", Guid.NewGuid().ToString(), StringComparison.Ordinal);
        if (route == "DELETE /api/v1/pages/{pageId}/blocks/{blockId}")
        {
            path += "?rowVersion=" + Uri.EscapeDataString(Stale);
        }

        var request = new HttpRequestMessage(HttpMethod.Parse(parts[0]), new Uri(path, UriKind.Relative));
        switch (RouteBodies[route]())
        {
            case OwnerBody:
                request.Content = JsonContent.Create(new { userId = await app.Factory.UserIdAsync(GuideFixture.Eve) });
                break;
            case UploadBody upload:
                var form = new MultipartFormDataContent();
                var file = new ByteArrayContent(upload.Image);
                file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                form.Add(file, "file", "screenshot.png");
                form.Add(new StringContent(upload.RowVersion), "rowVersion");
                request.Content = form;
                break;
            case { } body:
                request.Content = JsonContent.Create(body);
                break;
        }

        return request;
    }

    private static bool IsApi(string route) => route.Split(' ', 2)[1].StartsWith("/api/", StringComparison.Ordinal);

    private async Task AssertUnchangedAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var page = await GuideData.QueryAsync(app.Factory, db => db.Pages.AsNoTracking().SingleAsync(p => p.Id == app.Page.Id, ct));
        (page.Title, page.DeletedUtc).Should().Be((PageFixture.PageTitle, (DateTime?)null));
        var blocks = await GuideData.QueryAsync(app.Factory, db => db.PageBlocks.AsNoTracking().Where(b => b.PageId == app.Page.Id).OrderBy(b => b.SortOrder).ToListAsync(ct));
        blocks.Select(b => b.Id).Should().Equal(app.Page.HeadingId, app.Page.TextId, app.Page.GuideBlockId, app.Page.ImageId, app.Page.FileId, app.Page.VideoId);
        blocks.Should().OnlyContain(b => !b.Html.Contains("pwned") && !b.Text.Contains("pwned"));
        blocks.Single(b => b.Id == app.Page.ImageId).RowVersion.Should().Equal(Convert.FromBase64String(app.Page.Image.GetProperty("rowVersion").GetString()!), "nobody here may replace the image");
        (await GuideData.QueryAsync(app.Factory, db => db.TrashEntries.AnyAsync(ct))).Should().BeFalse("nobody here may move the page to the trash");
        (await GuideData.QueryAsync(app.Factory, db => db.WorkspacePageTemplates.AnyAsync(ct))).Should().BeFalse("nobody here may save the page as a template");
        (await GuideData.QueryAsync(app.Factory, db => db.ItemTags.AnyAsync(t => t.ItemType == ItemType.Page, ct))).Should().BeFalse("nobody here may tag the page");
        (await GuideData.QueryAsync(app.Factory, db => db.Favourites.AnyAsync(f => f.ItemType == ItemType.Page, ct))).Should().BeFalse("nobody here may favourite the page");
        (await GuideData.QueryAsync(app.Factory, db => db.Grants.AnyAsync(g => g.ItemType == ItemType.Page, ct))).Should().BeFalse("nobody here may give access to the page");
        var space = await app.Factory.PersonalSpaceAsync(await app.Factory.WorkspaceIdAsync(GuideFixture.Acme), await app.Factory.UserIdAsync(GuideFixture.Ed));
        page.FolderId.Should().Be(space!.Id, "nobody here may move the page");
        page.OwnerId.Should().Be(await app.Factory.UserIdAsync(GuideFixture.Ed), "nobody here may give the page away");
        (await GuideData.QueryAsync(app.Factory, db => db.ShareLinks.AnyAsync(l => l.PageId == app.Page.Id, ct))).Should().BeFalse("nobody here may share the page by a link");
        (await GuideData.QueryAsync(app.Factory, db => db.PageVersions.AnyAsync(v => v.Kind != GuideVersionKind.Automatic || v.Name != null, ct)))
            .Should().BeFalse("nobody here may save, name or restore a version of the page");
        (await GuideData.QueryAsync(app.Factory, db => db.PageReviews.AnyAsync(ct))).Should().BeFalse("nobody here may send the page for review");
        (await GuideData.QueryAsync(app.Factory, db => db.Comments.AnyAsync(c => c.ItemType == ItemType.Page, ct))).Should().BeFalse("nobody here may comment on the page");
        (await GuideData.QueryAsync(app.Factory, db => db.ExportFiles.AnyAsync(e => e.PageId == app.Page.Id, ct))).Should().BeFalse("nobody here may export the page");
        (await GuideData.QueryAsync(app.Factory, db => db.PageViews.AnyAsync(ct))).Should().BeFalse("nobody here read the page, and its owner is not counted");
        (await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AnyAsync(m => m.Type == Nabu.Core.Events.ItemViewed.Name, ct)))
            .Should().BeFalse("ADR 0080: nor is a reading on its way to being counted");
    }
}
