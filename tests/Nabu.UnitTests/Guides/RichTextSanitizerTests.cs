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

    [Fact]
    public void EDT07_step_text_keeps_callouts_and_joins_the_lines_the_editor_writes()
    {
        var result = _sanitizer.SanitizeStep("<p>Open Settings.</p>"
            + "<div class=\"nabu-callout\" data-callout=\"warning\">Line <strong>one</strong></div>"
            + "<div class=\"nabu-callout\" data-callout=\"warning\">Line two</div>"
            + "<div class=\"nabu-callout\" data-callout=\"tip\">A tip</div><p>Then save.</p>");

        result.Html.Should().Be("<p>Open Settings.</p>"
            + "<div class=\"nabu-callout\" data-callout=\"warning\"><p>Line <strong>one</strong></p><p>Line two</p></div>"
            + "<div class=\"nabu-callout\" data-callout=\"tip\"><p>A tip</p></div><p>Then save.</p>");
        result.Text.Should().Be("Open Settings.\nLine one\nLine two\nA tip\nThen save.");
    }

    [Fact]
    public void EDT07_a_callout_keeps_its_blocks_and_comes_back_the_same()
    {
        const string Stored = "<div class=\"nabu-callout\" data-callout=\"note\"><p>First</p><ul><li>One</li></ul><p>Last</p></div>";

        _sanitizer.SanitizeStep(Stored).Html.Should().Be(Stored);
        _sanitizer.SanitizeStep(_sanitizer.SanitizeStep(Stored).Html).Html.Should().Be(Stored);
    }

    [Theory]
    [InlineData("<div data-callout=\"DANGER\" class=\"other\" id=\"x\" onclick=\"alert(1)\" style=\"color:red\">Hi</div>", "<div class=\"nabu-callout\" data-callout=\"danger\"><p>Hi</p></div>")]
    [InlineData("<div class=\"nabu-callout\" data-callout=\"tip\"><script>alert(1)</script><img src=x onerror=alert(1)>Hi</div>", "<div class=\"nabu-callout\" data-callout=\"tip\"><p>Hi</p></div>")]
    [InlineData("<div class=\"nabu-callout\" data-callout=\"shout\">Hi</div>", "<p>Hi</p>")]
    [InlineData("<div class=\"nabu-callout\">Hi</div>", "<p>Hi</p>")]
    [InlineData("<p data-callout=\"tip\">Hi</p>", "<p>Hi</p>")]
    [InlineData("<ul><li><div class=\"nabu-callout\" data-callout=\"tip\">Hi</div></li></ul>", "<ul><li>Hi</li></ul>")]
    [InlineData("<div class=\"nabu-callout\" data-callout=\"tip\"><div class=\"nabu-callout\" data-callout=\"danger\">Hi</div></div>", "<div class=\"nabu-callout\" data-callout=\"tip\"><p>Hi</p></div>")]
    [InlineData("<div><div class=\"nabu-callout\" data-callout=\"tip\">Hi</div></div>", "<div class=\"nabu-callout\" data-callout=\"tip\"><p>Hi</p></div>")]
    [InlineData("<div class=\"nabu-callout\" data-callout=\"tip\"></div><div class=\"nabu-callout\" data-callout=\"note\"> <br> </div><p>Hi</p>", "<p>Hi</p>")]
    public void EDT07_callouts_are_sanitised_and_only_whole_top_level_ones_stay(string html, string expected) =>
        _sanitizer.SanitizeStep(html).Html.Should().Be(expected);

    [Fact]
    public void EDT07_text_that_is_not_a_step_keeps_no_callouts() =>
        _sanitizer.Sanitize("<div class=\"nabu-callout\" data-callout=\"tip\">Hi</div>").Html.Should().Be("Hi");
}
