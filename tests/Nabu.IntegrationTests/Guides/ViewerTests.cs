using System.Net;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.IntegrationTests.Infrastructure;
using SkiaSharp;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// SHR-03: the read-only viewer and the image addresses it uses. Everyone who can see a guide reads it with blur,
/// crop and highlight baked into the images (PRV-02); the original screenshot never reaches the page.
/// </summary>
public sealed class ViewerTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    [Theory]
    [InlineData(GuideFixture.Ed)]
    [InlineData(GuideFixture.Eve)]
    [InlineData(GuideFixture.Vic)]
    [InlineData(GuideFixture.Ada)]
    public async Task Everyone_who_can_see_the_guide_reads_its_steps_in_order(string person)
    {
        var page = await app.Browser(person).OpenAsync($"/guides/{app.Guide.Id}");

        page.QuerySelector("h1")!.TextContent.Should().Be("How to file an expense");
        page.QuerySelector("article.guide > header")!.TextContent.Should().Contain("2 steps").And.Contain("expenses.example.com");
        var steps = page.QuerySelectorAll("ol.guide-steps > li").ToList();
        steps.Select(s => s.GetAttribute("data-step-id")).Should().Equal(app.Guide.ImageStepId.ToString(), app.Guide.TextStepId.ToString());
        steps[0].QuerySelector(".step-number")!.TextContent.Should().Be("1");
        steps[0].QuerySelector(".step-text strong")!.TextContent.Should().Be("New expense");
        steps[1].QuerySelector(".step-text")!.TextContent.Should().Be("Wait for the receipt to upload.");
        steps[1].QuerySelector("img").Should().BeNull("a text-only step has no image");

        var image = steps[0].QuerySelector("img")!;
        image.GetAttribute("src").Should().Be($"/guides/{app.Guide.Id}/steps/{app.Guide.ImageStepId}/image");
        image.GetAttribute("loading").Should().Be("lazy");
        image.GetAttribute("width").Should().Be(GuideData.ImageWidth.ToString(System.Globalization.CultureInfo.InvariantCulture));
        image.GetAttribute("height").Should().Be(GuideData.ImageHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
        image.GetAttribute("alt").Should().Be("Screenshot of step 1: Click New expense", "A11Y-03: the step's text describes its screenshot");

        var html = page.DocumentElement.OuterHtml;
        html.Should().NotContain(app.Guide.ImageKey).And.NotContain("/media/", "the page holds no signed or original image address");
    }

    [Theory]
    [InlineData(GuideFixture.Nia)]
    [InlineData(GuideFixture.Mallory)]
    public async Task People_who_cannot_see_the_guide_get_the_same_404_as_for_a_missing_guide(string person)
    {
        var hidden = await app.Browser(person).GetAsync($"/guides/{app.Guide.Id}");
        var missing = await app.Browser(person).GetAsync($"/guides/{Guid.NewGuid()}");

        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var hiddenBody = await hidden.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var missingBody = await missing.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        hiddenBody.Should().NotContain("How to file an expense");
        Normalize(hiddenBody).Should().Be(Normalize(missingBody));
    }

    [Theory]
    [InlineData(GuideFixture.Vic)]
    [InlineData(GuideFixture.Ed)]
    public async Task Step_images_redirect_to_a_flattened_image_signed_for_the_reader(string person)
    {
        var browser = app.Browser(person);
        var response = await browser.GetAsync($"/guides/{app.Guide.Id}/steps/{app.Guide.ImageStepId}/image");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var location = TestBrowser.Location(response);
        location.Should().StartWith("/media/renditions/").And.Contain("aud=").And.Contain($"ctx=g{app.Guide.Id:N}");
        location.Should().NotContain(app.Guide.ImageKey, "even editors read the flattened image here");

        var image = await browser.GetAsync(location);
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        var bytes = await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        GuideData.SecretDetail(bytes).Should().BeLessThan(40, "the blurred region is destroyed in what readers get");

        // The signed address is for this reader only.
        var other = person == GuideFixture.Ed ? GuideFixture.Vic : GuideFixture.Ed;
        (await app.Browser(other).GetAsync(location)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_step_of_another_guide_or_without_a_screenshot_has_no_image()
    {
        var other = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Another guide");
        var ed = app.Browser(GuideFixture.Ed);

        (await ed.GetAsync($"/guides/{app.Guide.Id}/steps/{other.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ed.GetAsync($"/guides/{app.Guide.Id}/steps/{app.Guide.TextStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ed.GetAsync($"/guides/{app.Guide.Id}/steps/{Guid.NewGuid()}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Vic can see the first guide but not the other: its step cannot be reached through the first guide either.
        (await app.Browser(GuideFixture.Vic).GetAsync($"/guides/{app.Guide.Id}/steps/{other.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_thumbnail_is_rendered_on_demand_from_the_first_screenshot()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Fresh guide without renditions", uniqueImage: true);
        var ed = app.Browser(GuideFixture.Ed);
        (await app.Factory.RenditionsAsync(guide.ImageStepId)).Should().BeEmpty();

        var response = await ed.GetAsync($"/guides/{guide.Id}/thumbnail");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = TestBrowser.Location(response);
        location.Should().StartWith("/media/renditions/");
        (await app.Factory.RenditionsAsync(guide.ImageStepId)).Should().ContainSingle().Which.Size.Should().Be(RenditionSizes.Full, "a 400 px screenshot is its own thumbnail");
        var bytes = await (await ed.GetAsync(location)).Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        using var bitmap = SKBitmap.Decode(bytes);
        bitmap.Width.Should().Be(GuideData.ImageWidth, "the screenshot is narrower than a thumbnail, so it is not enlarged");

        var textOnly = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Words only", steps: ["Read the policy"]);
        (await ed.GetAsync($"/guides/{textOnly}/thumbnail")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_page_reserves_the_size_of_the_cropped_image()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Cropped guide");
        await app.Factory.SetViewAsync(guide.ImageStepId, GuideData.SeededView with { Crop = new ImageRect(20, 10, 300, 200) });

        var page = await app.Browser(GuideFixture.Ed).OpenAsync($"/guides/{guide.Id}");

        var image = page.QuerySelector("img.step-image")!;
        image.GetAttribute("width").Should().Be("300");
        image.GetAttribute("height").Should().Be("200");
        var flattened = await app.Browser(GuideFixture.Ed).GetAsync(TestBrowser.Location(await app.Browser(GuideFixture.Ed).GetAsync(image.GetAttribute("src")!)));
        using var bitmap = SKBitmap.Decode(await flattened.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        (bitmap.Width, bitmap.Height).Should().Be((300, 200));
    }

    [Fact]
    public async Task The_description_is_shown_as_stored_sanitised_html()
    {
        var ed = app.Browser(GuideFixture.Ed);
        var created = await ed.SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new { title = "Described", descriptionHtml = "<p>Read <em>carefully</em><script>alert(1)</script></p>" });
        var id = (await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<GuideDto>(created.Content, TestContext.Current.CancellationToken))!.Id;

        var page = await ed.OpenAsync($"/guides/{id}");

        page.QuerySelector(".guide-description em")!.TextContent.Should().Be("carefully");
        page.QuerySelectorAll(".guide-description script").Should().BeEmpty();
        page.DocumentElement.OuterHtml.Should().NotContain("alert(1)");
    }

    /// <summary>The 404 page differs only in per-request tokens (antiforgery, CSP nonce).</summary>
    private static string Normalize(string html) =>
        System.Text.RegularExpressions.Regex.Replace(html, "(content|value|nonce)=\"[^\"]*\"", "$1=\"\"");
}
