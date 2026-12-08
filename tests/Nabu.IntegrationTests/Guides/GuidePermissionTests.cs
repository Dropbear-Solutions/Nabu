using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Media;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// ADR 0003 and PRV-02 inside one workspace: who can read, edit and delete a guide, and who receives original
/// screenshots (editors) or flattened, blur-safe ones (everyone else, including share-link viewers).
/// </summary>
public sealed class GuidePermissionTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    [Theory]
    [InlineData(GuideFixture.Olive, HttpStatusCode.OK, "Manage")]
    [InlineData(GuideFixture.Ada, HttpStatusCode.OK, "Manage")]
    [InlineData(GuideFixture.Ed, HttpStatusCode.OK, "Manage")]
    [InlineData(GuideFixture.Eve, HttpStatusCode.OK, "Edit")]
    [InlineData(GuideFixture.Vic, HttpStatusCode.OK, "View")]
    [InlineData(GuideFixture.Nia, HttpStatusCode.NotFound, null)]
    public async Task Reading(string person, HttpStatusCode expected, string? permission)
    {
        var response = await app.Browser(person).SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{app.Guide.Id}");

        response.StatusCode.Should().Be(expected);
        if (permission is not null)
        {
            var guide = await response.Content.ReadFromJsonAsync<GuideDto>(TestContext.Current.CancellationToken);
            guide!.Permission.Should().Be(permission);
            guide.Steps.Select(s => s.Number).Should().Equal(1, 2);
        }
    }

    [Theory]
    [InlineData(GuideFixture.Olive, HttpStatusCode.OK)]
    [InlineData(GuideFixture.Ada, HttpStatusCode.OK)]
    [InlineData(GuideFixture.Ed, HttpStatusCode.OK)]
    [InlineData(GuideFixture.Eve, HttpStatusCode.OK)]
    [InlineData(GuideFixture.Vic, HttpStatusCode.Forbidden)]
    [InlineData(GuideFixture.Nia, HttpStatusCode.NotFound)]
    public async Task Editing(string person, HttpStatusCode expected)
    {
        var rowVersion = await RowVersionAsync(app.Guide.Id);
        var response = await app.Browser(person).SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{app.Guide.Id}", new { rowVersion, status = "Draft" });

        response.StatusCode.Should().Be(expected);
    }

    [Theory]
    [InlineData(GuideFixture.Eve, HttpStatusCode.Forbidden)]
    [InlineData(GuideFixture.Vic, HttpStatusCode.Forbidden)]
    [InlineData(GuideFixture.Nia, HttpStatusCode.NotFound)]
    public async Task Only_the_owner_and_admins_delete(string person, HttpStatusCode expected)
    {
        (await app.Browser(person).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{app.Guide.Id}")).StatusCode.Should().Be(expected);
        (await GuideData.QueryAsync(app.Factory, db => db.Guides.AnyAsync(g => g.Id == app.Guide.Id && g.DeletedUtc == null, TestContext.Current.CancellationToken))).Should().BeTrue();
    }

    [Theory]
    [InlineData(GuideFixture.Ed)]
    [InlineData(GuideFixture.Ada)]
    [InlineData(GuideFixture.Olive)]
    public async Task A_deleted_guide_and_its_images_disappear_for_everyone(string deleter)
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Disposable guide");

        // PRV-07: the stored screenshot is for the workspace's Owners and Admins, such as Ada.
        var original = app.Factory.Sign(guide.ImageKey, MediaAudience.ForUser(await app.Factory.UserIdAsync(GuideFixture.Ada)), guide.Id);
        (await app.Browser(GuideFixture.Ada).GetAsync(original)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await app.Browser(deleter).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        foreach (var person in new[] { GuideFixture.Ed, GuideFixture.Olive })
        {
            (await app.Browser(person).SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        (await app.Browser(GuideFixture.Ada).GetAsync(original)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(GuideFixture.Ed)]
    [InlineData(GuideFixture.Eve)]
    [InlineData(GuideFixture.Ada)]
    public async Task Editors_receive_the_full_image_with_its_layers_and_the_blur_already_applied(string person)
    {
        var browser = app.Browser(person);
        var guide = await GetGuideAsync(browser, app.Guide.Id);
        var step = guide.Steps[0];

        step.Image!.Original.Should().BeTrue("the layers' coordinates are in this image's pixels");
        step.View!.Blurs.Should().Equal(GuideData.Secret);
        guide.Steps[1].Image.Should().BeNull("a text-only step has no image");
        step.Image.Url.Should().NotContain(app.Guide.ImageKey, "PRV-07: editors never receive the stored screenshot");

        var image = await browser.GetAsync(step.Image.Url);
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        image.Headers.CacheControl!.Private.Should().BeTrue();
        GuideData.SecretDetail(await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Should().BeLessThan(10, "the blur is baked into the editor's image too");
    }

    [Fact]
    public async Task Only_the_workspace_owners_and_admins_open_the_stored_screenshot_and_each_time_is_audited()
    {
        var path = $"/guides/{app.Guide.Id}/steps/{app.Guide.ImageStepId}/original";
        var ed = app.Browser(GuideFixture.Ed);
        (await ed.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound, "Ed manages the guide but is not an Admin");
        var edId = await app.Factory.UserIdAsync(GuideFixture.Ed);
        (await ed.GetAsync(app.Factory.Sign(app.Guide.ImageKey, MediaAudience.ForUser(edId), app.Guide.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound, "not even with a URL signed for him");

        var before = (await app.Factory.EventsAsync("image.original_viewed")).Count;
        var ada = app.Browser(GuideFixture.Ada);
        var redirect = await ada.GetAsync(path);
        TestBrowser.IsRedirect(redirect.StatusCode).Should().BeTrue();
        var image = await ada.GetAsync(TestBrowser.Location(redirect));
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        GuideData.SecretDetail(await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Should().BeGreaterThan(200, "the Admin sees what the blur hides");
        (await app.Factory.EventsAsync("image.original_viewed")).Should().HaveCount(before + 1);
    }

    [Fact]
    public async Task Viewers_receive_only_the_flattened_image_with_the_region_destroyed()
    {
        var vic = app.Browser(GuideFixture.Vic);
        var guide = await GetGuideAsync(vic, app.Guide.Id);
        var step = guide.Steps[0];

        step.Image!.Original.Should().BeFalse();
        step.View.Should().BeNull("viewers never learn where the blurred regions are or receive the layers");
        step.Image.Url.Should().NotContain(app.Guide.ImageKey);
        var image = await vic.GetAsync(step.Image.Url);
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        GuideData.SecretDetail(await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Should().BeLessThan(10);

        // The original stays out of reach, whoever the URL names.
        var vicId = await app.Factory.UserIdAsync(GuideFixture.Vic);
        var edId = await app.Factory.UserIdAsync(GuideFixture.Ed);
        (await vic.GetAsync(app.Factory.Sign(app.Guide.ImageKey, MediaAudience.ForUser(vicId), app.Guide.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await vic.GetAsync(app.Factory.Sign(app.Guide.ImageKey, MediaAudience.ForUser(edId), app.Guide.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Changing_the_view_retires_the_old_flattened_image_at_once()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Guide with a late blur");
        await app.Factory.ShareAsync(guide.Id, GuideFixture.Vic, SharePermission.View);
        var vic = app.Browser(GuideFixture.Vic);
        var before = (await GetGuideAsync(vic, guide.Id)).Steps[0].Image!.Url;
        (await vic.GetAsync(before)).StatusCode.Should().Be(HttpStatusCode.OK);

        // An editor blurs one more region: the image rendered before it must not be served any more.
        await app.Factory.SetViewAsync(guide.ImageStepId, GuideData.SeededView with { Blurs = [GuideData.Secret, new ImageRect(300, 10, 80, 20)] });

        (await vic.GetAsync(before)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var after = (await GetGuideAsync(vic, guide.Id)).Steps[0].Image!.Url;
        after.Should().NotBe(before);
        (await vic.GetAsync(after)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Removing_a_share_or_a_member_takes_effect_on_the_next_request()
    {
        using var rex = await app.Browser(GuideFixture.Olive).AddMemberAsync(app.Factory, "rex@example.com", WorkspaceRole.Editor);
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Guide shared with Rex");
        await app.Factory.ShareAsync(guide.Id, "rex@example.com", SharePermission.Edit);
        var original = (await GetGuideAsync(rex, guide.Id)).Steps[0].Image!.Url;
        (await rex.GetAsync(original)).StatusCode.Should().Be(HttpStatusCode.OK);

        await app.Factory.UnshareAsync(guide.Id, "rex@example.com");
        (await rex.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await rex.GetAsync(original)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await app.Factory.ShareAsync(guide.Id, "rex@example.com", SharePermission.Edit);
        (await rex.GetAsync(original)).StatusCode.Should().Be(HttpStatusCode.OK);
        await app.Factory.RemoveMemberAsync(GuideFixture.Acme, "rex@example.com");
        (await rex.GetAsync(original)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a share means nothing without membership");
    }

    [Fact]
    public async Task A_demoted_owner_keeps_reading_and_commenting_on_their_guide_but_no_longer_edits_it()
    {
        using var dee = await app.Browser(GuideFixture.Olive).AddMemberAsync(app.Factory, "dee@example.com", WorkspaceRole.Editor);
        var guide = await app.Factory.CreateGuideAsync("dee@example.com", "Dee's guide");

        await app.Factory.SetRoleAsync(GuideFixture.Acme, "dee@example.com", WorkspaceRole.Viewer);

        var read = await GetGuideAsync(dee, guide.Id);
        read.Permission.Should().Be("Comment", "Viewers reach at most Comment, even on a guide they own (ADR 0025)");
        read.Steps[0].Image!.Original.Should().BeFalse();
        var rowVersion = await RowVersionAsync(guide.Id);
        (await dee.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion, title = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_anyone_link_shows_flattened_images_without_signing_in_until_it_is_revoked()
    {
        var link = await app.Factory.CreateLinkAsync(app.Guide.Id, LinkAccess.Anyone);
        var flattened = await app.Factory.FlattenedUrlAsync(app.Guide.ImageStepId, MediaAudience.ForLink(link));
        using var anonymous = new TestBrowser(app.Factory);

        var image = await anonymous.GetAsync(flattened);
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        GuideData.SecretDetail(await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Should().BeLessThan(10);
        (await anonymous.GetAsync(app.Factory.Sign(app.Guide.ImageKey, MediaAudience.ForLink(link), app.Guide.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound, "a link never reaches the original");

        await app.Factory.RevokeLinkAsync(link);

        (await anonymous.GetAsync(flattened)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_workspace_link_needs_membership_of_the_guides_workspace()
    {
        var link = await app.Factory.CreateLinkAsync(app.Guide.Id, LinkAccess.Workspace);
        var flattened = await app.Factory.FlattenedUrlAsync(app.Guide.ImageStepId, MediaAudience.ForLink(link));
        using var anonymous = new TestBrowser(app.Factory);

        (await app.Browser(GuideFixture.Nia).GetAsync(flattened)).StatusCode.Should().Be(HttpStatusCode.OK, "any member may open a workspace link");
        (await anonymous.GetAsync(flattened)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Browser(GuideFixture.Mallory).GetAsync(flattened)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_link_to_one_guide_does_not_open_the_images_of_another()
    {
        var other = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Another guide");
        var link = await app.Factory.CreateLinkAsync(other.Id, LinkAccess.Anyone);
        var flattened = await app.Factory.FlattenedUrlAsync(app.Guide.ImageStepId, MediaAudience.ForLink(link));
        using var anonymous = new TestBrowser(app.Factory);

        (await anonymous.GetAsync(flattened)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<GuideDto> GetGuideAsync(TestBrowser browser, Guid guideId)
    {
        var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<GuideDto>(TestContext.Current.CancellationToken))!;
    }

    private Task<string> RowVersionAsync(Guid guideId) =>
        GuideData.QueryAsync(app.Factory, async db => Convert.ToBase64String(await db.Guides.Where(g => g.Id == guideId).Select(g => g.RowVersion).SingleAsync(TestContext.Current.CancellationToken)));
}

public sealed record GuideDto(Guid Id, string Title, string DescriptionHtml, string Status, string Permission, string RowVersion, IReadOnlyList<StepDto> Steps);

public sealed record StepDto(Guid Id, int Number, string ActionType, string InstructionHtml, StepImageDto? Image, StepViewDto? View, string RowVersion);

public sealed record StepImageDto(string Url, int Width, int Height, bool Original);

public sealed record StepViewDto(ImageRect? Highlight, bool HighlightVisible, ImageRect? Crop, IReadOnlyList<ImageRect> Blurs, int Version = 1, IReadOnlyList<Annotation>? Annotations = null);
