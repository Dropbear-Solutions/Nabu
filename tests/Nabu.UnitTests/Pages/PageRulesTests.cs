using Microsoft.Extensions.Localization;
using Nabu.Core.Pages;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Pages;

namespace Nabu.UnitTests.Pages;

/// <summary>
/// PAG-02 and PAG-05 (ADR 0059): only YouTube and Vimeo addresses become videos, and only their IDs are kept; uploaded
/// files keep a safe name; an MP4 is recognised by its first box; every template starts with headings and text.
/// </summary>
public sealed class PageRulesTests
{
    private static readonly IStringLocalizer English = new NeutralStringLocalizer();

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", VideoProvider.YouTube, "dQw4w9WgXcQ")]
    [InlineData("https://youtube.com/watch?feature=share&v=dQw4w9WgXcQ&t=42", VideoProvider.YouTube, "dQw4w9WgXcQ")]
    [InlineData("https://m.youtube.com/watch?v=dQw4w9WgXcQ", VideoProvider.YouTube, "dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?t=42", VideoProvider.YouTube, "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/embed/dQw4w9WgXcQ", VideoProvider.YouTube, "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ", VideoProvider.YouTube, "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ/", VideoProvider.YouTube, "dQw4w9WgXcQ")]
    [InlineData("  https://vimeo.com/76979871  ", VideoProvider.Vimeo, "76979871")]
    [InlineData("https://player.vimeo.com/video/76979871", VideoProvider.Vimeo, "76979871")]
    [InlineData("https://player.vimeo.com/video/76979871?h=", VideoProvider.Vimeo, "76979871")]

    // PAG-02: an unlisted Vimeo video keeps its hash, from either address form.
    [InlineData("https://vimeo.com/123456/abcdef1234", VideoProvider.Vimeo, "123456/abcdef1234")]
    [InlineData("https://www.vimeo.com/123456/abcdef1234/?share=copy", VideoProvider.Vimeo, "123456/abcdef1234")]
    [InlineData("https://player.vimeo.com/video/123456?h=abcdef1234", VideoProvider.Vimeo, "123456/abcdef1234")]
    [InlineData("https://player.vimeo.com/video/123456?badge=0&h=ABCDEF1234&autopause=0", VideoProvider.Vimeo, "123456/ABCDEF1234")]
    [InlineData("https://player.vimeo.com/video/123456789012?h=0123456789abcdef012", VideoProvider.Vimeo, "123456789012/0123456789abcdef012")]
    public void YouTube_and_Vimeo_addresses_give_the_provider_and_the_id(string address, VideoProvider provider, string id)
    {
        VideoLinks.TryParse(address, out var parsedProvider, out var parsedId).Should().BeTrue();
        (parsedProvider, parsedId).Should().Be((provider, id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("dQw4w9WgXcQ")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://youtu.be/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com.evil.example/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://evil.example/youtu.be/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=short")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ<script>")]
    [InlineData("https://www.youtube.com/channel/UCuAXFkgsw1L7xaCfnd5JJOw")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ/../../evil")]
    [InlineData("https://vimeo.com/channels/staffpicks")]
    [InlineData("https://vimeo.com/76979871/extra")]
    [InlineData("https://player.vimeo.com/76979871")]

    // PAG-02: an unlisted video's hash is hexadecimal, 6 to 19 characters, and comes in one of the two forms only.
    [InlineData("https://player.vimeo.com/video/76979871?h=abc")]
    [InlineData("https://player.vimeo.com/video/76979871?h=abcdef12345678901234")]
    [InlineData("https://player.vimeo.com/video/76979871?h=abcdef%2F1234")]
    [InlineData("https://player.vimeo.com/video/76979871?h=abcdef1234%26autoplay%3D1")]
    [InlineData("https://player.vimeo.com/video/76979871?h=ghijkl1234")]
    [InlineData("https://player.vimeo.com/video/76979871/abcdef1234")]
    [InlineData("https://vimeo.com/76979871/abcdef1234/more")]
    [InlineData("https://vimeo.com/76979871/abc-def1234")]
    [InlineData("https://vimeo.com/abcdef1234/76979871")]
    [InlineData("https://example.com/video.mp4")]
    public void Anything_else_is_not_a_video(string? address)
    {
        VideoLinks.TryParse(address, out var provider, out var id).Should().BeFalse();
        (provider, id).Should().Be((VideoProvider.Upload, string.Empty));
    }

    [Fact]
    public void Pages_embed_the_players_that_set_no_tracking_cookies()
    {
        VideoLinks.PlayerUrl(VideoProvider.YouTube, "dQw4w9WgXcQ").Should().Be("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ");
        VideoLinks.PlayerUrl(VideoProvider.Vimeo, "76979871").Should().Be("https://player.vimeo.com/video/76979871?dnt=1");
        VideoLinks.WatchUrl(VideoProvider.Vimeo, "76979871").Should().Be("https://vimeo.com/76979871");

        // PAG-02: an unlisted Vimeo video's player gets its hash as h, still without tracking.
        VideoLinks.PlayerUrl(VideoProvider.Vimeo, "123456/abcdef1234").Should().Be("https://player.vimeo.com/video/123456?h=abcdef1234&dnt=1");
        VideoLinks.WatchUrl(VideoProvider.Vimeo, "123456/abcdef1234").Should().Be("https://vimeo.com/123456/abcdef1234");
        VideoLinks.TryParse(VideoLinks.WatchUrl(VideoProvider.Vimeo, "123456/abcdef1234"), out _, out var again).Should().BeTrue("a workspace file brings it back through its address");
        again.Should().Be("123456/abcdef1234");
        ("123456789012/0123456789abcdef012".Length <= PageBlock.VideoIdMaxLength).Should().BeTrue();
        FluentActions.Invoking(() => VideoLinks.PlayerUrl(VideoProvider.Upload, "x")).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"C:\Users\ed\notes<1>.html", "notes1.html")]
    [InlineData("\"quoted\":name?.txt", "quotedname.txt")]
    [InlineData("line\r\nbreak.txt", "linebreak.txt")]
    [InlineData("...", "file")]
    [InlineData("", "file")]
    [InlineData(null, "file")]
    public void Uploaded_files_keep_a_safe_name(string? name, string expected) => PageService.CleanFileName(name).Should().Be(expected);

    [Fact]
    public void A_long_file_name_keeps_its_end_and_so_its_extension()
    {
        var name = new string('a', 400) + ".docx";
        var clean = PageService.CleanFileName(name);
        clean.Should().HaveLength(PageBlock.FileNameMaxLength).And.EndWith(".docx");
    }

    [Fact]
    public void An_mp4_starts_with_its_file_type_box()
    {
        PageService.IsMp4([0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m']).Should().BeTrue();
        PageService.IsMp4("<html><body>"u8).Should().BeFalse();
        PageService.IsMp4([0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y']).Should().BeFalse("too short");
        PageService.IsMp4([]).Should().BeFalse();
    }

    [Fact]
    public void Every_template_has_a_name_and_starts_with_headings_and_text_only()
    {
        var templates = PageTemplates.All(English);
        templates.Select(t => t.Key).Should().Equal(PageTemplates.Blank, PageTemplates.Sop, PageTemplates.Onboarding, PageTemplates.Training, PageTemplates.Runbook, PageTemplates.TicketResponse);
        templates.Should().OnlyContain(t => t.Name.Length > 0 && t.Name.Length <= Page.TitleMaxLength && t.Description.Length > 0);
        templates.Single(t => t.Key == PageTemplates.Blank).Blocks.Should().BeEmpty();
        foreach (var template in templates.Where(t => t.Key != PageTemplates.Blank))
        {
            template.Blocks.Should().NotBeEmpty();
            template.Blocks[0].Kind.Should().Be(PageBlockKind.Heading, template.Key);
            template.Blocks.Should().OnlyContain(b => (b.Kind == PageBlockKind.Heading && b.Level == 2 && b.Text.Length <= PageBlock.HeadingMaxLength) || (b.Kind == PageBlockKind.Text && b.Level == null));
        }

        PageTemplates.Find(null, English)!.Key.Should().Be(PageTemplates.Blank);
        PageTemplates.Find("runbook", English)!.Name.Should().Be("Runbook");
        PageTemplates.Find("Runbook", English).Should().BeNull("keys are exact");
        PageTemplates.Find("evil", English).Should().BeNull();
    }
}
