using Nabu.Core.Workspaces;

namespace Nabu.UnitTests.Workspaces;

/// <summary>SHR-06 (ADR 0060): only real sites go into a Content Security Policy's frame-ancestors.</summary>
public sealed class EmbedSitesTests
{
    [Theory]
    [InlineData("https://intranet.example.com", "https://intranet.example.com")]
    [InlineData("  HTTPS://Intranet.Example.COM/  ", "https://intranet.example.com")]
    [InlineData("https://wiki.example.com:8443", "https://wiki.example.com:8443")]
    [InlineData("https://wiki.example.com:443", "https://wiki.example.com")]
    [InlineData("https://*.example.com", "https://*.example.com")]
    [InlineData("https://10.0.0.5", "https://10.0.0.5")]
    [InlineData("http://localhost:5173", "http://localhost:5173")]
    [InlineData("https://bücher.example", "https://xn--bcher-kva.example")]
    public void A_site_is_written_as_its_origin(string value, string expected) => EmbedSites.Normalise(value).Should().Be(expected);

    [Theory]
    [InlineData("")]
    [InlineData("intranet.example.com")]
    [InlineData("http://intranet.example.com")]
    [InlineData("https://intranet.example.com/wiki")]
    [InlineData("https://intranet.example.com?x=1")]
    [InlineData("https://intranet.example.com#top")]
    [InlineData("https://user:pass@intranet.example.com")]
    [InlineData("https://*.com")]
    [InlineData("https://*")]
    [InlineData("https://intra*.example.com")]
    [InlineData("http://*.localhost")]
    [InlineData("javascript:alert(1)")]
    [InlineData("'self'")]
    [InlineData("https://example.com; script-src *")]
    [InlineData("data:")]
    public void Anything_else_is_refused(string value) => EmbedSites.Normalise(value).Should().BeNull();

    [Fact]
    public void A_list_is_split_on_lines_spaces_and_commas_each_site_once()
    {
        EmbedSites.Parse("https://a.example.com\r\nhttps://B.example.com, https://a.example.com/\n\n https://*.c.example.com")
            .Should().Equal("https://a.example.com", "https://b.example.com", "https://*.c.example.com");
        EmbedSites.Parse(null).Should().BeEmpty();
        EmbedSites.Parse("https://a.example.com\nnot a site").Should().BeNull("one bad line refuses the list");
    }
}
