using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Workspaces;

namespace Nabu.IntegrationTests.Guides;

/// <summary>LIB-01, EDT-04, EDT-05 and SEC-14 through the guide API.</summary>
public sealed class GuideApiTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    [Fact]
    public async Task An_editor_creates_a_draft_with_a_tidy_title_and_sanitised_description()
    {
        var response = await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new
        {
            title = "  Submit   a  timesheet ",
            descriptionHtml = "<p>For <strong>contractors</strong><script>alert(1)</script></p><img src=x onerror=alert(2)>",
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        json.Should().Contain("\"status\":\"Draft\"").And.Contain("\"permission\":\"Manage\"").And.NotContain("alert");
        var guide = JsonSerializer.Deserialize<GuideDto>(json, JsonSerializerOptions.Web)!;
        response.Headers.Location!.OriginalString.Should().Be($"/api/v1/guides/{guide.Id}");
        guide.Title.Should().Be("Submit a timesheet");
        guide.DescriptionHtml.Should().Be("<p>For <strong>contractors</strong></p>");
        guide.Steps.Should().BeEmpty();

        var stored = await GuideData.QueryAsync(app.Factory, db => db.Guides.AsNoTracking().SingleAsync(g => g.Id == guide.Id, TestContext.Current.CancellationToken));
        stored.DescriptionText.Should().Be("For contractors");
        stored.OwnerId.Should().Be(await app.Factory.UserIdAsync(GuideFixture.Ed));
    }

    [Fact]
    public async Task An_empty_title_becomes_untitled_and_bad_titles_are_refused()
    {
        var untitled = await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new { title = "" });
        (await untitled.Content.ReadFromJsonAsync<GuideDto>(TestContext.Current.CancellationToken))!.Title.Should().Be(GuideService.UntitledTitle);

        foreach (var title in new[] { new string('x', Guide.TitleMaxLength + 1), "Tab\u0007bell" })
        {
            var response = await app.Browser(GuideFixture.Ed).SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new { title });
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, title);
            (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("errors");
        }
    }

    [Fact]
    public async Task Viewers_cannot_create_guides() =>
        (await app.Browser(GuideFixture.Vic).SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new { title = "Nope" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

    [Fact]
    public async Task The_library_lists_what_each_person_can_see_newest_first()
    {
        var mine = await CreateAsync(GuideFixture.Nia, "Nia's private notes");

        var nia = await ListAsync(GuideFixture.Nia);
        nia.Items.Select(i => i.Id).Should().Contain(mine).And.NotContain(app.Guide.Id, "Nia has no share of Ed's guide");
        nia.Items[0].Id.Should().Be(mine, "newest change first");

        var vic = await ListAsync(GuideFixture.Vic);
        vic.Items.Should().ContainSingle(i => i.Id == app.Guide.Id).Which.Permission.Should().Be("View");
        vic.Items.Select(i => i.Id).Should().NotContain(mine);

        var olive = await ListAsync(GuideFixture.Olive);
        olive.Items.Select(i => i.Id).Should().Contain([mine, app.Guide.Id], "owners and admins see every guide");
        var summary = olive.Items.Single(i => i.Id == app.Guide.Id);
        (summary.StepCount, summary.Owner.DisplayName, summary.SourceDomain).Should().Be((2, "ed", "expenses.example.com"));

        var page = await ListAsync(GuideFixture.Olive, "?page=2&pageSize=1");
        (page.Page, page.PageSize, page.Total, page.Items.Count).Should().Be((2, 1, olive.Total, 1));
        page.Items[0].Id.Should().Be(olive.Items[1].Id);
    }

    [Fact]
    public async Task The_library_shows_a_thumbnail_only_while_it_is_current()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Guide with a thumbnail", uniqueImage: true);
        (await ListAsync(GuideFixture.Ed)).Items.Single(i => i.Id == guide.Id).Thumbnail.Should().BeNull("lists never render");

        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var step = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Steps.AsNoTracking().SingleAsync(s => s.Id == guide.ImageStepId, TestContext.Current.CancellationToken);
            await scope.ServiceProvider.GetRequiredService<GuideMediaService>().EnsureRenditionAsync(step, RenditionSizes.Thumbnail, TestContext.Current.CancellationToken);
        }

        var thumbnail = (await ListAsync(GuideFixture.Ed)).Items.Single(i => i.Id == guide.Id).Thumbnail!;
        thumbnail.Width.Should().Be(RenditionSizes.Thumbnail);
        thumbnail.Original.Should().BeFalse();
        var image = await app.Browser(GuideFixture.Ed).GetAsync(thumbnail.Url);
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        image.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");

        await app.Factory.SetViewAsync(guide.ImageStepId, StepView.Default);

        (await ListAsync(GuideFixture.Ed)).Items.Single(i => i.Id == guide.Id).Thumbnail.Should().BeNull();
        (await app.Browser(GuideFixture.Ed).GetAsync(thumbnail.Url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Edits_use_optimistic_concurrency()
    {
        var id = await CreateAsync(GuideFixture.Ed, "Concurrency");
        var ed = app.Browser(GuideFixture.Ed);
        var first = await GetAsync(ed, id);

        var saved = await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{id}", new { rowVersion = first.RowVersion, title = "Renamed", descriptionHtml = "<p onclick=x>Why</p>", status = "Published" });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        var newVersion = (await saved.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("rowVersion").GetString();
        newVersion.Should().NotBe(first.RowVersion);

        var stale = await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{id}", new { rowVersion = first.RowVersion, title = "Lost update" });
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("title").GetString().Should().Contain("changed");

        (await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{id}", new { title = "No version" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{id}", new { rowVersion = "bm90LWEtdmVyc2lvbg==", title = "Bad version" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var current = await GetAsync(ed, id);
        (current.Title, current.DescriptionHtml, current.Status, current.RowVersion).Should().Be(("Renamed", "<p>Why</p>", "Published", newVersion));
    }

    [Fact]
    public async Task A_guide_stores_its_language_and_editors_can_change_it()
    {
        // L10N-03: a new guide is in its author's profile language.
        var id = await CreateAsync(GuideFixture.Ed, "Language");
        var ed = app.Browser(GuideFixture.Ed);
        var created = await ReadAsync(ed, id);
        created.GetProperty("language").GetString().Should().Be(await GuideData.QueryAsync(app.Factory, db => db.Users.Where(u => u.Email == GuideFixture.Ed).Select(u => u.Culture).SingleAsync(TestContext.Current.CancellationToken)));

        var saved = await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{id}", new { rowVersion = created.GetProperty("rowVersion").GetString(), language = "pt-br" });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await saved.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        body.GetProperty("language").GetString().Should().Be("pt-BR", "the culture name is stored as .NET spells it");
        (await ReadAsync(ed, id)).GetProperty("language").GetString().Should().Be("pt-BR");

        foreach (var wrong in new[] { "", "not a language", "xx-QQ", new string('a', 40) })
        {
            var refused = await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{id}", new { rowVersion = body.GetProperty("rowVersion").GetString(), language = wrong });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"\"{wrong}\" is not a language");
        }

        (await ReadAsync(ed, id)).GetProperty("language").GetString().Should().Be("pt-BR");
    }

    private static async Task<JsonElement> ReadAsync(TestBrowser browser, Guid id) =>
        await (await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{id}")).Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);

    [Fact]
    public async Task Cookie_calls_that_change_something_need_the_antiforgery_token_but_bearer_calls_do_not()
    {
        var id = await CreateAsync(GuideFixture.Ed, "CSRF target");
        var ed = app.Browser(GuideFixture.Ed);
        var version = (await GetAsync(ed, id)).RowVersion;

        var forged = await ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{id}", new { rowVersion = version, title = "Forged" }, antiforgery: false);
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{id}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ed.SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new { title = "Forged" }, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await GetAsync(ed, id)).Title.Should().Be("CSRF target");

        using var bearer = await app.BearerAsync(GuideFixture.Ed);
        var response = await bearer.PatchAsJsonAsync($"/api/v1/guides/{id}", new { rowVersion = version, title = "From the extension" }, TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetAsync(ed, id)).Title.Should().Be("From the extension");
    }

    [Fact]
    public async Task Bearer_clients_choose_the_workspace_with_a_header()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        using var bearer = await app.BearerAsync(GuideFixture.Vic);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/guides");
        request.Headers.Add(CurrentWorkspace.HeaderName, acme.ToString());
        var response = await bearer.SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<GuideListDto>(TestContext.Current.CancellationToken))!.Items.Select(i => i.Id).Should().Contain(app.Guide.Id);

        using var unknown = new HttpRequestMessage(HttpMethod.Get, "/api/v1/guides");
        unknown.Headers.Add(CurrentWorkspace.HeaderName, "not-a-guid");
        (await bearer.SendAsync(unknown, TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task<Guid> CreateAsync(string person, string title)
    {
        var response = await app.Browser(person).SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new { title });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<GuideDto>(TestContext.Current.CancellationToken))!.Id;
    }

    private static async Task<GuideDto> GetAsync(TestBrowser browser, Guid id) =>
        (await (await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{id}")).Content.ReadFromJsonAsync<GuideDto>(TestContext.Current.CancellationToken))!;

    private async Task<GuideListDto> ListAsync(string person, string query = "")
    {
        var response = await app.Browser(person).SendJsonAsync(HttpMethod.Get, "/api/v1/guides" + query);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<GuideListDto>(TestContext.Current.CancellationToken))!;
    }
}

public sealed record GuideListDto(IReadOnlyList<GuideSummaryDto> Items, int Total, int Page, int PageSize, string? Search = null);

public sealed record GuideSummaryDto(Guid Id, string Title, string Status, string? SourceDomain, PersonDto Owner, int StepCount, string Permission, StepImageDto? Thumbnail);

public sealed record PersonDto(Guid Id, string DisplayName);
