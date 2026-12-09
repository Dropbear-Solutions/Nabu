using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// SHR-01 and SHR-02, acceptance criterion 9: sharing a guide with members (View or Edit, capped by their role) and
/// through its link ("workspace members" or "anyone with the link"). Only people who manage the guide share it; a
/// link only ever grants reading with blur-safe images, and revoking it stops the page and its images at once.
/// </summary>
public sealed partial class SharingTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    [Fact]
    public async Task The_owner_shares_with_a_member_then_changes_and_removes_the_share()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Closing the month");
        var nia = await app.Factory.UserIdAsync(GuideFixture.Nia);
        var niaBrowser = app.Browser(GuideFixture.Nia);
        (await niaBrowser.GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var shared = await ShareAsync(Ed, guide.Id, nia, "Edit", HttpStatusCode.OK);
        shared.Should().BeEquivalentTo(new ShareDto(nia, "nia", GuideFixture.Nia, "Editor", "Edit", "Edit"));
        var list = await ListAsync(Ed, guide.Id);
        list.Owner.DisplayName.Should().Be("ed");
        list.People.Should().ContainSingle().Which.Should().Be(shared);
        (await GuideAsync(niaBrowser, guide.Id)).Permission.Should().Be("Edit");
        (await niaBrowser.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion = (await GuideAsync(niaBrowser, guide.Id)).RowVersion, title = "Closing the month (Nia)" }))
            .StatusCode.Should().Be(HttpStatusCode.OK, "an Edit share lets an Editor change the guide");

        (await ShareAsync(Ed, guide.Id, nia, "View", HttpStatusCode.OK)).Permission.Should().Be("View");
        (await GuideAsync(niaBrowser, guide.Id)).Permission.Should().Be("View");
        (await niaBrowser.GetAsync($"/guides/{guide.Id}/edit")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}/shares/{nia}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}/shares/{nia}")).StatusCode.Should().Be(HttpStatusCode.NoContent, "removing twice is not an error");
        (await ListAsync(Ed, guide.Id)).People.Should().BeEmpty();
        (await niaBrowser.GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_viewer_can_be_given_view_but_never_edit()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Booking leave");
        var vic = await app.Factory.UserIdAsync(GuideFixture.Vic);

        var refused = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/shares/{vic}", new { permission = "Edit" });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(refused)).Should().Be("vic is a Viewer in this workspace, so they can only read guides.");

        var shared = await ShareAsync(Ed, guide.Id, vic, "View", HttpStatusCode.OK);
        shared.MaxPermission.Should().Be("View");
        (await GuideAsync(app.Browser(GuideFixture.Vic), guide.Id)).Permission.Should().Be("View");
    }

    [Theory]
    [InlineData(GuideFixture.Mallory, "That person is not a member of this workspace.")]
    [InlineData(GuideFixture.Ed, "ed owns this guide.")]
    [InlineData(GuideFixture.Ada, "ada is a workspace admin and can already open and manage every guide.")]
    [InlineData(GuideFixture.Olive, "Olive Owner is a workspace owner and can already open and manage every guide.")]
    public async Task Shares_go_only_to_members_who_do_not_already_have_the_guide(string person, string error)
    {
        var userId = await app.Factory.UserIdAsync(person);

        var response = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{app.Guide.Id}/shares/{userId}", new { permission = "View" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(response)).Should().Be(error);
    }

    [Fact]
    public async Task A_share_needs_a_known_person_and_a_permission()
    {
        var nia = await app.Factory.UserIdAsync(GuideFixture.Nia);

        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{app.Guide.Id}/shares/{Guid.NewGuid()}", new { permission = "View" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{app.Guide.Id}/shares/{nia}", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{app.Guide.Id}/shares/{nia}", new { permission = "Manage" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{app.Guide.Id}/shares/{nia}", new { permission = 3 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ListAsync(Ed, app.Guide.Id)).People.Select(p => p.Email).Should().BeEquivalentTo([GuideFixture.Eve, GuideFixture.Vic]);
    }

    [Theory]
    [InlineData(GuideFixture.Eve)]
    [InlineData(GuideFixture.Vic)]
    public async Task People_with_a_share_cannot_share_the_guide_further(string person)
    {
        var browser = app.Browser(person);
        var nia = await app.Factory.UserIdAsync(GuideFixture.Nia);

        foreach (var (method, url, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, $"/api/v1/guides/{app.Guide.Id}/shares", null),
            (HttpMethod.Get, $"/api/v1/guides/{app.Guide.Id}/shares/candidates", null),
            (HttpMethod.Put, $"/api/v1/guides/{app.Guide.Id}/shares/{nia}", new { permission = "View" }),
            (HttpMethod.Delete, $"/api/v1/guides/{app.Guide.Id}/shares/{nia}", null),
            (HttpMethod.Get, $"/api/v1/guides/{app.Guide.Id}/link", null),
            (HttpMethod.Put, $"/api/v1/guides/{app.Guide.Id}/link", new { access = "Anyone" }),
            (HttpMethod.Delete, $"/api/v1/guides/{app.Guide.Id}/link", null),
        })
        {
            (await browser.SendJsonAsync(method, url, body)).StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{method} {url}");
        }

        (await ListAsync(Ed, app.Guide.Id)).People.Select(p => p.Email).Should().BeEquivalentTo([GuideFixture.Eve, GuideFixture.Vic]);
        var viewer = await browser.OpenAsync($"/guides/{app.Guide.Id}");
        viewer.QuerySelector("#share-guide").Should().BeNull();
        viewer.QuerySelector("#share-dialog").Should().BeNull();
    }

    [Fact]
    public async Task Admins_share_any_guide_and_the_share_button_is_for_managers()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Ordering stationery");
        var ada = app.Browser(GuideFixture.Ada);
        var nia = await app.Factory.UserIdAsync(GuideFixture.Nia);

        await ShareAsync(ada, guide.Id, nia, "View", HttpStatusCode.OK);

        foreach (var browser in new[] { Ed, ada })
        {
            var viewer = await browser.OpenAsync($"/guides/{guide.Id}");
            viewer.QuerySelector("#share-guide")!.GetAttribute("data-bs-target").Should().Be("#share-dialog");
            viewer.QuerySelector("#share-dialog")!.GetAttribute("data-url").Should().Be($"/api/v1/guides/{guide.Id}");
            viewer.QuerySelectorAll("script[src]").Select(s => s.GetAttribute("src")).Should().Contain(src => src!.StartsWith("/js/pages/share-dialog.", StringComparison.Ordinal));
            var editor = await browser.OpenAsync($"/guides/{guide.Id}/edit");
            editor.QuerySelector("#share-guide").Should().NotBeNull();
            editor.QuerySelector("#share-dialog").Should().NotBeNull();
        }
    }

    [Fact]
    public async Task Candidates_are_members_who_could_still_get_a_share()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Requesting a laptop");
        await ShareAsync(Ed, guide.Id, await app.Factory.UserIdAsync(GuideFixture.Eve), "Edit", HttpStatusCode.OK);

        // Other tests in this class may add members (Rex); the fixture's people are what matters here.
        var all = await CandidatesAsync(guide.Id, "");
        all.Select(c => c.Email).Should().Contain([GuideFixture.Nia, GuideFixture.Vic])
            .And.NotContain([GuideFixture.Ed, GuideFixture.Eve, GuideFixture.Ada, GuideFixture.Olive, GuideFixture.Mallory]);
        all.Select(c => c.DisplayName).Should().BeInAscendingOrder(StringComparer.OrdinalIgnoreCase);
        all.Should().ContainSingle(c => c.Email == GuideFixture.Vic).Which.MaxPermission.Should().Be("View");
        all.Should().ContainSingle(c => c.Email == GuideFixture.Nia).Which.MaxPermission.Should().Be("Edit");

        (await CandidatesAsync(guide.Id, "VIC@")).Select(c => c.Email).Should().Equal(GuideFixture.Vic);
        (await CandidatesAsync(guide.Id, "ni")).Select(c => c.Email).Should().Equal(GuideFixture.Nia);
        (await CandidatesAsync(guide.Id, "%")).Should().BeEmpty("the text is matched literally, not as a LIKE pattern");
        (await CandidatesAsync(guide.Id, "_")).Should().BeEmpty();
        (await CandidatesAsync(guide.Id, "mallory")).Should().BeEmpty("people from another workspace are never offered");
        (await CandidatesAsync(guide.Id, new string('x', 5000))).Should().BeEmpty();
    }

    [Fact]
    public async Task Removing_a_member_removes_their_shares_so_rejoining_starts_with_none()
    {
        const string rex = "rex@example.com";
        var rexBrowser = await app.Browser(GuideFixture.Olive).AddMemberAsync(app.Factory, rex, WorkspaceRole.Editor);
        var rexId = await app.Factory.UserIdAsync(rex);
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Locking up");
        await ShareAsync(Ed, guide.Id, rexId, "Edit", HttpStatusCode.OK);
        (await rexBrowser.GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var olive = await app.Factory.UserIdAsync(GuideFixture.Olive);
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var workspaces = scope.ServiceProvider.GetRequiredService<WorkspaceService>();
            (await workspaces.RemoveMemberAsync(acme, olive, rexId, TestContext.Current.CancellationToken)).Succeeded.Should().BeTrue();
            await workspaces.AddMemberAsync(acme, rexId, WorkspaceRole.Editor, TestContext.Current.CancellationToken);
        }

        (await GuideData.QueryAsync(app.Factory, db => db.Grants.AnyAsync(s => s.PrincipalId == rexId, TestContext.Current.CancellationToken))).Should().BeFalse();
        (await rexBrowser.GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_link_is_created_once_with_the_workspace_default_copied_again_and_changed()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Resetting a password");
        (await LinkStateAsync(guide.Id)).Should().BeEquivalentTo(new ShareLinkStateDto(null, "Workspace"));

        var created = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link");
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var link = (await created.Content.ReadFromJsonAsync<ShareLinkDto>(TestContext.Current.CancellationToken))!;
        link.Access.Should().Be("Workspace", "the workspace default applies when no access is given");
        link.CreatedBy.Should().Be("ed");
        var token = TokenOf(link);

        (await LinkStateAsync(guide.Id)).Link.Should().Be(link, "the link can be copied again later");
        var anyone = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" });
        anyone.StatusCode.Should().Be(HttpStatusCode.OK, "a guide has one link; this changes it");
        (await anyone.Content.ReadFromJsonAsync<ShareLinkDto>(TestContext.Current.CancellationToken)).Should().Be(link with { Access = "Anyone" });
        (await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Everyone" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var stored = await GuideData.QueryAsync(app.Factory, db => db.ShareLinks.AsNoTracking().Where(l => l.GuideId == guide.Id).ToListAsync(TestContext.Current.CancellationToken));
        stored.Should().ContainSingle();
        stored[0].TokenHash.Should().Equal(SHA256.HashData(Encoding.ASCII.GetBytes(token)), "only the hash is used to find the link");
        stored[0].TokenProtected.Should().NotContain(token, "the copy kept for the dialog is encrypted");
        app.Factory.Logs.AllText.Should().NotContain(token, "link tokens are never logged");
    }

    [Fact]
    public async Task An_anyone_link_opens_the_guide_without_signing_in_with_blur_safe_images_until_it_is_revoked()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Submitting a timesheet");
        var link = await CreateLinkAsync(guide.Id, "Anyone");
        var token = TokenOf(link);
        using var anonymous = new TestBrowser(app.Factory);

        var response = await anonymous.GetAsync($"/s/{token}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.GetValues("X-Robots-Tag").Should().ContainSingle().Which.Should().Be("noindex, nofollow");
        var page = await anonymous.OpenAsync($"/s/{token}");
        page.QuerySelector("h1")!.TextContent.Should().Be("Submitting a timesheet");
        page.QuerySelector("meta[name=robots]")!.GetAttribute("content").Should().Be("noindex, nofollow");
        page.QuerySelector("#open-in-nabu").Should().BeNull();
        page.QuerySelector("#edit-guide").Should().BeNull();
        page.QuerySelector("#share-guide").Should().BeNull();
        var html = page.DocumentElement.OuterHtml;
        html.Should().NotContain(guide.ImageKey).And.NotContain("/media/").And.NotContain("request-verification-token");
        var imageUrl = page.QuerySelector($"li[data-step-id='{guide.ImageStepId}'] img")!.GetAttribute("src")!;
        imageUrl.Should().Be($"/s/{token}/steps/{guide.ImageStepId}/image");

        var redirect = await anonymous.GetAsync(imageUrl);
        redirect.StatusCode.Should().Be(HttpStatusCode.Redirect);
        redirect.Headers.CacheControl!.NoStore.Should().BeTrue();
        var media = TestBrowser.Location(redirect);
        media.Should().StartWith("/media/").And.Contain($"aud=l{link.Id:N}", "the image is signed for the link, not for a person");
        var image = await anonymous.GetAsync(media);
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        GuideData.SecretDetail(await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Should().BeLessThan(10, "the blurred region is destroyed (PRV-02)");

        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}/link")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await anonymous.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.GetAsync(imageUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.GetAsync(media)).StatusCode.Should().Be(HttpStatusCode.NotFound, "even an image URL handed out before the revoke stops working");
        (await LinkStateAsync(guide.Id)).Link.Should().BeNull();

        var replacement = await CreateLinkAsync(guide.Id, "Anyone");
        TokenOf(replacement).Should().NotBe(token, "a new link gets a new address");
        (await anonymous.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.GetAsync($"/s/{TokenOf(replacement)}")).StatusCode.Should().Be(HttpStatusCode.OK);
        app.Factory.Logs.AllText.Should().NotContain(token, "link tokens are never logged, not even the requests that carry them");
    }

    [Fact]
    public async Task A_workspace_link_asks_visitors_to_sign_in_and_opens_only_for_members()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Booking a meeting room");
        var token = TokenOf(await CreateLinkAsync(guide.Id, "Workspace"));
        var imageUrl = $"/s/{token}/steps/{guide.ImageStepId}/image";
        using var anonymous = new TestBrowser(app.Factory);

        var signIn = await anonymous.GetAsync($"/s/{token}");
        signIn.StatusCode.Should().Be(HttpStatusCode.Redirect);
        TestBrowser.Location(signIn).Should().Be($"/Account/Login?ReturnUrl=%2Fs%2F{token}");
        (await anonymous.GetAsync(imageUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var nia = await app.Browser(GuideFixture.Nia).OpenAsync($"/s/{token}");
        nia.QuerySelector("h1")!.TextContent.Should().Be("Booking a meeting room", "any member may open a workspace link, shared or not");
        nia.QuerySelector("#open-in-nabu").Should().BeNull("Nia cannot open the guide in Nabu itself");
        var niaImage = await app.Browser(GuideFixture.Nia).GetAsync(imageUrl);
        niaImage.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await app.Browser(GuideFixture.Nia).GetAsync(TestBrowser.Location(niaImage))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await anonymous.GetAsync(TestBrowser.Location(niaImage))).StatusCode.Should().Be(HttpStatusCode.NotFound, "the image of a workspace link needs a member too");

        var ed = await Ed.OpenAsync($"/s/{token}");
        ed.QuerySelector("#open-in-nabu")!.GetAttribute("href").Should().Be($"/guides/{guide.Id}");

        var mallory = await app.Browser(GuideFixture.Mallory).GetAsync($"/s/{token}");
        mallory.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Browser(GuideFixture.Mallory).GetAsync(imageUrl)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Unknown_malformed_revoked_and_deleted_links_all_answer_the_same_404()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Claiming mileage");
        var revoked = TokenOf(await CreateLinkAsync(guide.Id, "Anyone"));
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}/link")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var deletedGuide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Old process");
        var deleted = TokenOf(await CreateLinkAsync(deletedGuide.Id, "Anyone"));
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{deletedGuide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var anonymous = new TestBrowser(app.Factory);

        var bodies = new List<string>();
        foreach (var token in new[] { revoked, deleted, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_'), "abc", revoked + "x", new string('A', 43) })
        {
            var response = await anonymous.GetAsync($"/s/{token}");
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, token);
            bodies.Add(NoncePattern().Replace(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), string.Empty));
            (await anonymous.GetAsync($"/s/{token}/steps/{guide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound, token);
        }

        bodies.Distinct().Should().ContainSingle("a visitor cannot tell a revoked link from one that never existed");
    }

    [Fact]
    public async Task A_link_opens_only_the_images_of_its_own_guide()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Printing a badge");
        var token = TokenOf(await CreateLinkAsync(guide.Id, "Anyone"));
        using var anonymous = new TestBrowser(app.Factory);

        (await anonymous.GetAsync($"/s/{token}/steps/{app.Guide.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.GetAsync($"/s/{token}/steps/{guide.TextStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a text-only step has no image");
    }

    [Fact]
    public async Task Two_links_created_at_the_same_moment_end_up_as_one()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Raising an invoice");

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" })));

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created || r.StatusCode == HttpStatusCode.OK);
        var links = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<ShareLinkDto>(TestContext.Current.CancellationToken)));
        links.Select(l => l!.Id).Distinct().Should().ContainSingle();
        (await GuideData.QueryAsync(app.Factory, db => db.ShareLinks.CountAsync(l => l.GuideId == guide.Id, TestContext.Current.CancellationToken))).Should().Be(1);
    }

    private static string TokenOf(ShareLinkDto link)
    {
        link.Url.Should().StartWith("https://nabu.test/s/", "share links are built from PublicBaseUrl");
        var token = link.Url![(link.Url.LastIndexOf('/') + 1)..];
        token.Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
        return token;
    }

    private async Task<ShareLinkDto> CreateLinkAsync(Guid guideId, string access)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guideId}/link", new { access });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<ShareLinkDto>(TestContext.Current.CancellationToken))!;
    }

    private async Task<ShareLinkStateDto> LinkStateAsync(Guid guideId)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}/link");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<ShareLinkStateDto>(TestContext.Current.CancellationToken))!;
    }

    private async Task<IReadOnlyList<CandidateDto>> CandidatesAsync(Guid guideId, string query)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}/shares/candidates?q={Uri.EscapeDataString(query)}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<CandidateDto>>(TestContext.Current.CancellationToken))!;
    }

    private static async Task<ShareDto> ShareAsync(TestBrowser browser, Guid guideId, Guid userId, string permission, HttpStatusCode expected)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guideId}/shares/{userId}", new { permission });
        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return (await response.Content.ReadFromJsonAsync<ShareDto>(TestContext.Current.CancellationToken))!;
    }

    private static async Task<SharesDto> ListAsync(TestBrowser browser, Guid guideId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}/shares");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<SharesDto>(TestContext.Current.CancellationToken))!;
    }

    private static async Task<GuideDto> GuideAsync(TestBrowser browser, Guid guideId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<GuideDto>(TestContext.Current.CancellationToken))!;
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken)).GetProperty("title").GetString();

    [GeneratedRegex("(content|value|nonce)=\"[^\"]*\"")]
    private static partial Regex NoncePattern();
}

/// <summary>SEC-11 and SHR-02: share-link pages and images are rate-limited, since no sign-in stands in front of them.</summary>
public sealed class ShareLinkRateLimitTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Too_many_share_link_requests_from_one_address_get_429()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["RateLimiting:ShareLinkPermitLimit"] = "3";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var guide = await factory.CreateGuideAsync("owner@example.com");
        var created = await owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var url = (await created.Content.ReadFromJsonAsync<ShareLinkDto>(TestContext.Current.CancellationToken))!.Url!;
        var path = new Uri(url).AbsolutePath;
        using var anonymous = new TestBrowser(factory);

        var statuses = new List<HttpStatusCode>();
        foreach (var target in new[] { path, $"{path}/steps/{guide.ImageStepId}/image", "/s/" + new string('A', 43), path })
        {
            statuses.Add((await anonymous.GetAsync(target)).StatusCode);
        }

        statuses.Should().Equal(HttpStatusCode.OK, HttpStatusCode.Redirect, HttpStatusCode.NotFound, HttpStatusCode.TooManyRequests);
        (await owner.GetAsync($"/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.OK, "only share-link addresses are limited this way");
    }
}

public sealed record ShareDto(Guid UserId, string DisplayName, string Email, string Role, string Permission, string MaxPermission);

public sealed record SharesDto(PersonDto Owner, IReadOnlyList<ShareDto> People);

public sealed record CandidateDto(Guid UserId, string DisplayName, string Email, string Role, string MaxPermission);

public sealed record ShareLinkDto(Guid Id, string? Url, string Access, string CreatedBy, DateTime CreatedUtc);

public sealed record ShareLinkStateDto(ShareLinkDto? Link, string DefaultAccess);
