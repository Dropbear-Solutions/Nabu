using Nabu.Infrastructure.Guides;

namespace Nabu.UnitTests.Guides;

/// <summary>SEC-14 and EDT-01: rich text is sanitised with an allow-list on the server.</summary>
public sealed class RichTextSanitizerTests
{
    private readonly RichTextSanitizer _sanitizer = new();

    [Fact]
    public void Formatting_links_lists_and_code_are_kept()
    {
        var result = _sanitizer.Sanitize("<p>Click <strong>Save</strong> then <em>wait</em> for <code>OK</code>.</p><ul><li>One</li><li>Two</li></ul><p><a href=\"https://example.com/help\">Help</a></p>");

        result.Html.Should().Be("<p>Click <strong>Save</strong> then <em>wait</em> for <code>OK</code>.</p><ul><li>One</li><li>Two</li></ul>"
            + "<p><a href=\"https://example.com/help\" rel=\"noopener noreferrer nofollow\" target=\"_blank\">Help</a></p>");
        result.Text.Should().Be("Click Save then wait for OK.\nOne\nTwo\nHelp");
    }

    [Theory]
    [InlineData("<script>alert(1)</script><p>Hi</p>")]
    [InlineData("<p onclick=\"alert(1)\">Hi</p>")]
    [InlineData("<p>Hi<img src=x onerror=alert(1)></p>")]
    [InlineData("<p><a href=\"javascript:alert(1)\">Hi</a></p>")]
    [InlineData("<p><a href=\"data:text/html;base64,PHNjcmlwdD4=\">Hi</a></p>")]
    [InlineData("<p style=\"background:url(javascript:alert(1))\">Hi</p>")]
    [InlineData("<svg><script>alert(1)</script></svg><p>Hi</p>")]
    [InlineData("<iframe src=\"https://evil.example\"></iframe><p>Hi</p>")]
    [InlineData("<style>p{color:red}</style><p>Hi</p>")]
    [InlineData("<form action=\"https://evil.example\"><p>Hi</p><button>Go</button></form>")]
    [InlineData("<p class=\"x\" id=\"y\" data-x=\"1\">Hi</p>")]
    public void Scripts_handlers_dangerous_urls_and_unknown_markup_are_removed(string html)
    {
        var result = _sanitizer.Sanitize(html);

        result.Html.Should().NotContainAny("<script", "onclick", "onerror", "javascript:", "data:", "style", "<svg", "<iframe", "<img", "<form", "<button", "class=", "id=", "data-x", "alert");
        result.Text.Should().Be("Hi");
    }

    [Fact]
    public void Text_inside_unknown_elements_is_kept_and_escaped()
    {
        var result = _sanitizer.Sanitize("<div>Open <h2>Settings</h2></div><p>5 &lt; 6 &amp; &lt;b&gt;</p>");

        result.Html.Should().Be("Open Settings<p>5 &lt; 6 &amp; &lt;b&gt;</p>");
        result.Text.Should().Be("Open Settings\n5 < 6 & <b>", "text comes from the stored (sanitised) HTML");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<p><br></p>")]
    [InlineData("<p>   </p>")]
    public void Empty_input_gives_empty_text(string? html) =>
        _sanitizer.Sanitize(html).Should().Be(RichText.Empty);

    [Fact]
    public void Paragraph_escapes_plain_text() =>
        RichTextSanitizer.Paragraph("Type <b> & go").Should().Be("<p>Type &lt;b&gt; &amp; go</p>");
}
