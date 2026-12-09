using System.Net;
using Nabu.Core.Pages;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// PAG-02 and DEP-12 (ADR 0074): on a server set to show uploaded videos only (<c>Pages:AllowExternalVideos</c> false),
/// the API refuses YouTube and Vimeo addresses, the editor offers uploads only, and a video of those sites that a page
/// already holds is not shown and opens no frame for their players.
/// </summary>
public sealed class AirGappedVideoTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Olive = "olive@isolated.example";

    private readonly NabuAppFactory _factory = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
    private TestBrowser _olive = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory.Settings["Pages:AllowExternalVideos"] = "false";
        _factory.Settings["Pages:MaxVideoMegabytes"] = "1";
        _olive = new TestBrowser(_factory);
        await _olive.SetupOwnerAsync(_factory, Olive, "Isolated");
    }

    public async ValueTask DisposeAsync()
    {
        _olive.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Only_uploaded_videos_are_offered_and_shown()
    {
        var id = (await _olive.CreatePageAsync("Training")).Id();
        (await _olive.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{id}/blocks", new { kind = "Video", videoUrl = "https://youtu.be/dQw4w9WgXcQ" }).RefusedAsync())
            .Should().Contain("This server shows only uploaded videos. Upload an MP4 file.");
        var video = await _olive.AddBlockAsync(id, "Video");
        (await _olive.UpdateBlockAsync(id, video, new { videoUrl = "https://vimeo.com/76979871" }).RefusedAsync())
            .Should().Contain("This server shows only uploaded videos.");
        var uploaded = await _olive.UploadedAsync(id, video, PageApi.Mp4, "intro.mp4", "video/mp4");
        uploaded.GetProperty("videoProvider").GetString().Should().Be("Upload");

        // The editor has no address field, only the upload.
        var editor = await _olive.OpenAsync($"/pages/{id}/edit");
        var template = (AngleSharp.Html.Dom.IHtmlTemplateElement)editor.GetElementById("body-Video")!;
        template.Content.QuerySelector(".block-video-url").Should().BeNull();
        template.Content.QuerySelector("[data-action=choose-file]").Should().NotBeNull();

        // A YouTube video already on the page (from before the setting, or a workspace file) is not shown.
        await GuideData.ExecuteAsync(_factory, async db =>
        {
            var now = DateTime.UtcNow;
            db.PageBlocks.Add(new PageBlock { PageId = id, SortOrder = 5, Kind = PageBlockKind.Video, VideoProvider = VideoProvider.YouTube, VideoId = "dQw4w9WgXcQ", CreatedUtc = now, UpdatedUtc = now });
            await db.SaveChangesAsync(Ct);
        });
        var response = await _olive.GetAsync($"/pages/{id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync(Ct);
        html.Should().Contain("This video is on a site this server does not show.").And.NotContain("youtube").And.NotContain("page-video-load");
        html.Should().Contain($"/pages/{id}/blocks/{video.Id()}/video", "the uploaded video plays");
        string.Join(' ', response.Headers.GetValues("Content-Security-Policy")).Should().NotContain("youtube").And.NotContain("vimeo");
    }
}
