using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Infrastructure.Media;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Workspaces;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// SEC-15, acceptance criterion 11: a person from another workspace gets 404 for a guide and its images, whether
/// they use the browser (cookie) or the API (bearer token), and nothing changes (COL-01: comments included). Every route with a
/// <c>{guideId}</c>, API or page, must be listed in <see cref="Routes"/>; a test fails when a new one is not.
/// </summary>
public sealed class GuideIdorTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    /// <summary>Every guide route, with a request body a legitimate caller could send.</summary>
    private static readonly Dictionary<string, Func<object?>> RouteBodies = new()
    {
        ["GET /api/v1/guides/{guideId}"] = () => null,
        ["PATCH /api/v1/guides/{guideId}"] = () => new { rowVersion = "AAAAAAAAB9E=", title = "Taken over", descriptionHtml = "<p>pwned</p>" },
        ["DELETE /api/v1/guides/{guideId}"] = () => null,
        ["PUT /api/v1/guides/{guideId}/folder"] = () => new { folderId = Guid.NewGuid() },
        ["PUT /api/v1/guides/{guideId}/tags"] = () => new { tags = new[] { "pwned" } },
        ["PUT /api/v1/guides/{guideId}/favourite"] = () => null,
        ["DELETE /api/v1/guides/{guideId}/favourite"] = () => null,
        ["POST /api/v1/guides/{guideId}/steps"] = () => new { afterStepId = (Guid?)null, instructionHtml = "<p>pwned</p>" },
        ["PUT /api/v1/guides/{guideId}/steps/order"] = () => new { stepIds = Array.Empty<Guid>() },
        ["PATCH /api/v1/guides/{guideId}/steps/{stepId}"] = () => new { rowVersion = "AAAAAAAAB9E=", instructionHtml = "<p>pwned</p>", view = new { blurs = Array.Empty<object>() } },
        ["DELETE /api/v1/guides/{guideId}/steps/{stepId}"] = () => null,
        ["POST /api/v1/guides/{guideId}/steps/{stepId}/restore"] = () => null,
        ["POST /api/v1/guides/{guideId}/steps/{stepId}/duplicate"] = () => null,
        ["POST /api/v1/guides/{guideId}/steps/{stepId}/merge"] = () => new { rowVersion = "AAAAAAAAB9E=", nextRowVersion = "AAAAAAAAB9E=" },
        ["DELETE /api/v1/guides/{guideId}/steps/{stepId}/image"] = () => null,

        // EDT-06 (ADR 0056, amended): undoing a replaced or removed screenshot.
        ["POST /api/v1/guides/{guideId}/steps/{stepId}/image/restore"] = () => new { token = "pwned", rowVersion = "AAAAAAAAB9E=" },
        ["POST /api/v1/guides/{guideId}/steps/import"] = () => new { sourceGuideId = Guid.NewGuid() },
        ["POST /api/v1/guides/{guideId}/steps/{stepId}/image"] = () => new UploadBody(GuideData.Screenshot(), "AAAAAAAAB9E="),
        ["GET /api/v1/guides/{guideId}/steps/{stepId}/image"] = () => null,
        ["GET /api/v1/guides/{guideId}/shares"] = () => null,
        ["GET /api/v1/guides/{guideId}/shares/candidates"] = () => null,
        ["PUT /api/v1/guides/{guideId}/shares/{userId}"] = () => new { permission = "View" },
        ["DELETE /api/v1/guides/{guideId}/shares/{userId}"] = () => null,
        ["GET /api/v1/guides/{guideId}/access"] = () => null,
        ["GET /api/v1/guides/{guideId}/access/candidates"] = () => null,
        ["PUT /api/v1/guides/{guideId}/access/users/{userId}"] = () => new { level = "Manage" },
        ["DELETE /api/v1/guides/{guideId}/access/users/{userId}"] = () => null,
        ["PUT /api/v1/guides/{guideId}/access/teams/{teamId}"] = () => new { level = "Manage" },
        ["DELETE /api/v1/guides/{guideId}/access/teams/{teamId}"] = () => null,

        // COL-05: giving the guide to someone else, and who it could be given to.
        ["POST /api/v1/guides/{guideId}/owner"] = () => new OwnerBody(),
        ["GET /api/v1/guides/{guideId}/owner/candidates"] = () => null,
        ["GET /api/v1/guides/{guideId}/link"] = () => null,
        ["PUT /api/v1/guides/{guideId}/link"] = () => new { access = "Anyone" },
        ["DELETE /api/v1/guides/{guideId}/link"] = () => null,
        ["POST /api/v1/guides/{guideId}/exports"] = () => new { format = "Markdown" },
        ["GET /api/v1/guides/{guideId}/exports/{exportId}"] = () => null,
        ["GET /api/v1/guides/{guideId}/exports/{exportId}/file"] = () => null,
        ["POST /api/v1/guides/{guideId}/redactions/finish"] = () => null,
        // EDT-12 (ADR 0057): versions.
        ["GET /api/v1/guides/{guideId}/versions"] = () => null,
        ["POST /api/v1/guides/{guideId}/versions"] = () => new { name = "pwned" },
        ["PATCH /api/v1/guides/{guideId}/versions/{number}"] = () => new { name = "pwned" },
        ["GET /api/v1/guides/{guideId}/versions/{number}/diff"] = () => null,
        ["POST /api/v1/guides/{guideId}/versions/{number}/restore"] = () => null,
        // COL-04 (ADR 0058): reviews.
        ["GET /api/v1/guides/{guideId}/reviews/current"] = () => null,
        ["GET /api/v1/guides/{guideId}/reviews/candidates"] = () => null,
        ["POST /api/v1/guides/{guideId}/reviews"] = () => new { reviewerIds = Array.Empty<Guid>() },
        ["POST /api/v1/guides/{guideId}/reviews/{reviewId}/approve"] = () => new { comment = "pwned" },
        ["POST /api/v1/guides/{guideId}/reviews/{reviewId}/request-changes"] = () => new { comment = "pwned" },
        ["POST /api/v1/guides/{guideId}/reviews/{reviewId}/withdraw"] = () => null,
        // AI-02 to AI-05 (ADR 0062): suggestions. AI is off in this fixture, so these answer 404 to everyone signed in;
        // AiTests checks another workspace's 404 with AI on.
        ["GET /api/v1/guides/{guideId}/ai/suggestions"] = () => null,
        ["POST /api/v1/guides/{guideId}/ai/suggestions"] = () => new { kind = "StepText" },
        ["POST /api/v1/guides/{guideId}/ai/suggestions/{suggestionId}/accept"] = () => null,
        ["POST /api/v1/guides/{guideId}/ai/suggestions/{suggestionId}/reject"] = () => null,
        ["POST /api/v1/guides/{guideId}/ai/suggestions/reject-all"] = () => null,
        // ANL-01 (ADR 0063): how often it is read.
        ["GET /api/v1/guides/{guideId}/analytics"] = () => null,
        ["GET /api/v1/guides/{guideId}/comments"] = () => null,
        ["POST /api/v1/guides/{guideId}/comments"] = () => new { body = "pwned" },
        ["GET /api/v1/guides/{guideId}/comments/mention-candidates"] = () => null,
        ["PATCH /api/v1/guides/{guideId}/comments/{commentId}"] = () => new { body = "pwned" },
        ["DELETE /api/v1/guides/{guideId}/comments/{commentId}"] = () => null,
        ["POST /api/v1/guides/{guideId}/comments/{commentId}/resolve"] = () => null,
        ["POST /api/v1/guides/{guideId}/comments/{commentId}/reopen"] = () => null,
        ["GET /guides/{guideId}"] = () => null,
        ["GET /guides/{guideId}/edit"] = () => null,
        // PRV-06 (ADR 0075): "Review all", the guide's blurred areas awaiting review.
        ["GET /guides/{guideId}/redactions"] = () => null,
        ["GET /guides/{guideId}/analytics"] = () => null,
        // SHR-10 (ADR 0080): the print view the PDF is made from.
        ["GET /guides/{guideId}/print"] = () => null,
        ["GET /guides/{guideId}/steps/{stepId}/image"] = () => null,
        ["GET /guides/{guideId}/steps/{stepId}/editable"] = () => null,
        ["GET /guides/{guideId}/steps/{stepId}/original"] = () => null,
        ["GET /guides/{guideId}/thumbnail"] = () => null,
        ["GET /guides/{guideId}/versions/{number}/rows/{rowId}/image"] = () => null,
    };

    public static TheoryData<string> Routes => [.. RouteBodies.Keys];

    /// <summary>Routes of the API, which also accepts the extension's bearer tokens.</summary>
    public static TheoryData<string> ApiRoutes => [.. RouteBodies.Keys.Where(IsApi)];

    /// <summary>Routes for pages and their images, which only the browser's sign-in cookie opens.</summary>
    public static TheoryData<string> PageRoutes => [.. RouteBodies.Keys.Where(r => !IsApi(r))];

    [Fact]
    public void Every_route_that_takes_a_guide_id_is_covered_and_requires_a_guide_policy()
    {
        var guidePolicies = new[] { Policies.GuideView, Policies.GuideComment, Policies.GuideEdit, Policies.GuideManage };
        var endpoints = app.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.Parameters.Any(p => p.Name == "guideId"))
            // PAG-03 (ADR 0074): a page's routes that name a guide check the page first; PageIdorTests covers them.
            .Where(e => e.RoutePattern.Parameters.All(p => p.Name != "pageId"))
            .ToList();

        endpoints.Should().NotBeEmpty();
        foreach (var endpoint in endpoints)
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
            var template = "/" + endpoint.RoutePattern.RawText!.Trim('/')
                .Replace("{guideId:guid}", "{guideId}", StringComparison.Ordinal)
                .Replace("{stepId:guid}", "{stepId}", StringComparison.Ordinal)
                .Replace("{userId:guid}", "{userId}", StringComparison.Ordinal)
                .Replace("{teamId:guid}", "{teamId}", StringComparison.Ordinal)
                .Replace("{exportId:guid}", "{exportId}", StringComparison.Ordinal)
                .Replace("{commentId:guid}", "{commentId}", StringComparison.Ordinal)
                .Replace("{number:int}", "{number}", StringComparison.Ordinal)
                .Replace("{rowId:guid}", "{rowId}", StringComparison.Ordinal)
                .Replace("{reviewId:guid}", "{reviewId}", StringComparison.Ordinal)
                .Replace("{suggestionId:guid}", "{suggestionId}", StringComparison.Ordinal);
            foreach (var method in methods)
            {
                RouteBodies.Should().ContainKey($"{method} {template}", "every guide route needs a cross-workspace test");
            }

            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy)
                .Should().Contain(p => guidePolicies.Contains(p), $"{endpoint.DisplayName} must check the guide permission");
        }
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Another_workspace_gets_404_in_the_browser(string route)
    {
        var response = await SendAsCookieAsync(GuideFixture.Mallory, route, app.Guide.Id);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertUnchangedAsync();
    }

    [Theory]
    [MemberData(nameof(ApiRoutes))]
    public async Task Another_workspace_gets_404_through_the_api(string route)
    {
        using var client = await app.BearerAsync(GuideFixture.Mallory);
        var response = await SendAsync(client, route, app.Guide.Id);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertUnchangedAsync();
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_member_without_a_share_gets_404(string route)
    {
        (await SendAsCookieAsync(GuideFixture.Nia, route, app.Guide.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        if (IsApi(route))
        {
            using var client = await app.BearerAsync(GuideFixture.Nia);
            (await SendAsync(client, route, app.Guide.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await AssertUnchangedAsync();
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Anonymous_callers_get_401_from_the_api_and_the_sign_in_page_otherwise(string route)
    {
        using var anonymous = new TestBrowser(app.Factory);
        using var request = await RequestAsync(route, app.Guide.Id);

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
    [MemberData(nameof(PageRoutes))]
    public async Task Bearer_tokens_do_not_open_pages_even_for_people_with_access(string route)
    {
        using var client = await app.BearerAsync(GuideFixture.Ed);

        var response = await SendAsync(client, route, app.Guide.Id);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect, "outside /api only the sign-in cookie counts");
        TestBrowser.Location(response).Should().StartWith("/Account/Login");
    }

    [Fact]
    public async Task A_guide_in_another_workspace_looks_exactly_like_a_guide_that_does_not_exist()
    {
        var hidden = await SendAsCookieAsync(GuideFixture.Mallory, "GET /api/v1/guides/{guideId}", app.Guide.Id);
        var missing = await SendAsCookieAsync(GuideFixture.Mallory, "GET /api/v1/guides/{guideId}", Guid.NewGuid());

        hidden.StatusCode.Should().Be(missing.StatusCode);
        var hiddenBody = await hidden.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var missingBody = await missing.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        hiddenBody.GetProperty("title").GetString().Should().Be(missingBody.GetProperty("title").GetString());
        hiddenBody.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(missingBody.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Another_workspace_never_sees_the_guide_in_a_list_and_cannot_switch_into_the_workspace()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var mallory = app.Browser(GuideFixture.Mallory);

        var list = await mallory.SendJsonAsync(HttpMethod.Get, "/api/v1/guides");
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        (await list.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().NotContain(app.Guide.Id.ToString());

        var header = new Dictionary<string, string> { [CurrentWorkspace.HeaderName] = acme.ToString() };
        (await mallory.SendJsonAsync(HttpMethod.Get, "/api/v1/guides", headers: header)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var client = await app.BearerAsync(GuideFixture.Mallory);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/guides");
        request.Headers.Add(CurrentWorkspace.HeaderName, acme.ToString());
        (await client.SendAsync(request, TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Another_workspace_gets_404_for_the_images_even_with_a_valid_signed_url()
    {
        var ed = await app.Factory.UserIdAsync(GuideFixture.Ed);
        var ada = await app.Factory.UserIdAsync(GuideFixture.Ada);
        var mallory = await app.Factory.UserIdAsync(GuideFixture.Mallory);
        var flattenedForEd = await app.Factory.FlattenedUrlAsync(app.Guide.ImageStepId, MediaAudience.ForUser(ed));
        var flattenedForMallory = await app.Factory.FlattenedUrlAsync(app.Guide.ImageStepId, MediaAudience.ForUser(mallory));

        // PRV-07: the stored screenshot is for the workspace's Owners and Admins (Ada), not for Ed who edits the guide.
        var originalForAda = app.Factory.Sign(app.Guide.ImageKey, MediaAudience.ForUser(ada), app.Guide.Id);
        var originalForEd = app.Factory.Sign(app.Guide.ImageKey, MediaAudience.ForUser(ed), app.Guide.Id);
        var originalForMallory = app.Factory.Sign(app.Guide.ImageKey, MediaAudience.ForUser(mallory), app.Guide.Id);
        var withoutAudience = app.Factory.Sign(app.Guide.ImageKey, null, app.Guide.Id);

        // The legitimate audience can load them...
        (await app.Browser(GuideFixture.Ed).GetAsync(flattenedForEd)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Browser(GuideFixture.Ada).GetAsync(originalForAda)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Browser(GuideFixture.Ed).GetAsync(originalForEd)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // ...a leaked URL, or one signed for Mallory herself, is useless to her; and guide content always needs an audience.
        using var anonymous = new TestBrowser(app.Factory);
        foreach (var url in new[] { flattenedForEd, flattenedForMallory, originalForAda, originalForEd, originalForMallory, withoutAudience })
        {
            (await app.Browser(GuideFixture.Mallory).GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
            (await anonymous.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
        }

        (await app.Browser(GuideFixture.Ed).GetAsync(withoutAudience)).StatusCode.Should().Be(HttpStatusCode.NotFound, "guide images always carry an audience");
    }

    private async Task<HttpResponseMessage> SendAsCookieAsync(string person, string route, Guid guideId)
    {
        var browser = app.Browser(person);
        using var request = await RequestAsync(route, guideId);
        request.Headers.Add("RequestVerificationToken", await browser.AntiforgeryTokenAsync());
        return await browser.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, string route, Guid guideId)
    {
        using var request = await RequestAsync(route, guideId);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The request a legitimate caller would send to <paramref name="route"/>: JSON, or a multipart upload. Share
    /// routes name Eve, whose Edit share must survive; export routes name a real, finished export of Ed's; a transfer
    /// gives the guide to Eve.
    /// </summary>
    private async Task<HttpRequestMessage> RequestAsync(string route, Guid guideId)
    {
        var exportId = route.Contains("{exportId}", StringComparison.Ordinal) ? await app.ExportOfEdAsync() : Guid.Empty;
        var eve = await app.Factory.UserIdAsync(GuideFixture.Eve);
        var commentId = route.Contains("{commentId}", StringComparison.Ordinal) ? await app.CommentOfEdAsync() : Guid.Empty;
        var (method, path) = Split(route, guideId, eve, exportId, commentId);
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        switch (RouteBodies[route]())
        {
            case OwnerBody:
                request.Content = JsonContent.Create(new { userId = eve });
                break;
            case UploadBody upload:
                var form = new MultipartFormDataContent();
                var image = new ByteArrayContent(upload.Image);
                image.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                form.Add(image, "image", "screenshot.png");
                form.Add(new StringContent(upload.RowVersion), "rowVersion");
                request.Content = form;
                break;
            case { } body:
                request.Content = JsonContent.Create(body);
                break;
        }

        return request;
    }

    private (HttpMethod Method, string Path) Split(string route, Guid guideId, Guid userId, Guid exportId, Guid commentId)
    {
        var parts = route.Split(' ', 2);
        var path = parts[1]
            .Replace("{guideId}", guideId.ToString(), StringComparison.Ordinal)
            .Replace("{stepId}", app.Guide.ImageStepId.ToString(), StringComparison.Ordinal)
            .Replace("{userId}", userId.ToString(), StringComparison.Ordinal)
            .Replace("{teamId}", Guid.NewGuid().ToString(), StringComparison.Ordinal)
            .Replace("{exportId}", exportId.ToString(), StringComparison.Ordinal)
            .Replace("{commentId}", commentId.ToString(), StringComparison.Ordinal)
            .Replace("{number}", "1", StringComparison.Ordinal)
            .Replace("{rowId}", app.Guide.ImageStepId.ToString(), StringComparison.Ordinal)
            .Replace("{reviewId}", Guid.NewGuid().ToString(), StringComparison.Ordinal)
            .Replace("{suggestionId}", Guid.NewGuid().ToString(), StringComparison.Ordinal);
        return (HttpMethod.Parse(parts[0]), path);
    }

    private static bool IsApi(string route) => route.Split(' ', 2)[1].StartsWith("/api/", StringComparison.Ordinal);

    private async Task AssertUnchangedAsync()
    {
        (await GuideData.QueryAsync(app.Factory, db => db.ItemTags.AnyAsync(t => t.ItemId == app.Guide.Id, TestContext.Current.CancellationToken))).Should().BeFalse();
        (await GuideData.QueryAsync(app.Factory, db => db.Tags.AnyAsync(TestContext.Current.CancellationToken))).Should().BeFalse();
        (await GuideData.QueryAsync(app.Factory, db => db.Favourites.AnyAsync(f => f.ItemId == app.Guide.Id, TestContext.Current.CancellationToken))).Should().BeFalse();
        var guide = await GuideData.QueryAsync(app.Factory, db => db.Guides.AsNoTracking().SingleAsync(g => g.Id == app.Guide.Id, TestContext.Current.CancellationToken));
        guide.Title.Should().Be("How to file an expense");
        guide.DeletedUtc.Should().BeNull();
        guide.DescriptionText.Should().BeEmpty();
        guide.OwnerId.Should().Be(await app.Factory.UserIdAsync(GuideFixture.Ed), "nobody here may give the guide away");

        var steps = await GuideData.QueryAsync(app.Factory, db => db.Steps.IgnoreQueryFilters().AsNoTracking().Where(s => s.GuideId == app.Guide.Id).OrderBy(s => s.SortOrder).ToListAsync(TestContext.Current.CancellationToken));
        steps.Select(s => s.Id).Should().Equal(app.Guide.ImageStepId, app.Guide.TextStepId);
        steps.Should().OnlyContain(s => s.DeletedUtc == null && !s.InstructionText.Contains("pwned"));
        steps[0].ImageBlobKey.Should().Be(app.Guide.ImageKey);
        steps[0].ViewJson.Should().Be(GuideData.SeededView.ToJson());

        var eve = await app.Factory.UserIdAsync(GuideFixture.Eve);
        var vic = await app.Factory.UserIdAsync(GuideFixture.Vic);
        var shares = await GuideData.QueryAsync(app.Factory, db => db.Grants.AsNoTracking()
            .Where(s => s.ItemType == Core.Permissions.ItemType.Guide && s.ItemId == app.Guide.Id)
            .ToDictionaryAsync(s => s.PrincipalId, s => s.Level, TestContext.Current.CancellationToken));
        shares.Should().BeEquivalentTo(new Dictionary<Guid, Core.Permissions.AccessLevel> { [eve] = Core.Permissions.AccessLevel.Edit, [vic] = Core.Permissions.AccessLevel.View }, "nobody here may give or take access, to people or teams");
        (await GuideData.QueryAsync(app.Factory, db => db.ShareLinks.AnyAsync(l => l.GuideId == app.Guide.Id, TestContext.Current.CancellationToken)))
            .Should().BeFalse("nobody here may create a link to the guide");
        var ed = await app.Factory.UserIdAsync(GuideFixture.Ed);
        (await GuideData.QueryAsync(app.Factory, db => db.ExportFiles.Where(e => e.GuideId == app.Guide.Id).Select(e => e.RequestedByUserId).ToListAsync(TestContext.Current.CancellationToken)))
            .Should().OnlyContain(id => id == ed, "nobody here may export the guide");

        // COL-01: nobody here may comment, or edit, delete, resolve or reopen Ed's comment.
        var comments = await GuideData.QueryAsync(app.Factory, db => db.Comments.AsNoTracking().Where(c => c.ItemId == app.Guide.Id).ToListAsync(TestContext.Current.CancellationToken));
        comments.Should().OnlyContain(c => c.AuthorId == ed && c.Body == GuideFixture.CommentOfEdBody && c.EditedUtc == null && c.DeletedUtc == null && c.ResolvedUtc == null, "nobody here may comment");

        // COL-04: nobody here may send the guide for review, decide or withdraw.
        (await GuideData.QueryAsync(app.Factory, db => db.GuideReviews.AnyAsync(r => r.ItemId == app.Guide.Id, TestContext.Current.CancellationToken)))
            .Should().BeFalse("nobody here may send the guide for review");

        // EDT-12: nobody here may save, name or restore a version.
        (await GuideData.QueryAsync(app.Factory, db => db.GuideVersions.AnyAsync(v => v.GuideId == app.Guide.Id, TestContext.Current.CancellationToken)))
            .Should().BeFalse("nobody here may save or restore a version");
    }
}

/// <summary>A multipart image upload with its row version, as the editor sends it.</summary>
internal sealed record UploadBody(byte[] Image, string RowVersion);

/// <summary>COL-05: a transfer of the guide to a member who could own it (Eve).</summary>
internal sealed record OwnerBody;
