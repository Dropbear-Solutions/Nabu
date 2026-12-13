using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Guides;

namespace Nabu.UnitTests.Exports;

/// <summary>EXP-02: sanitised rich text becomes CommonMark, and nothing typed by a person becomes markup.</summary>
public sealed class HtmlToMarkdownTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("<p></p>", "")]
    [InlineData("<p>Click <strong>Save</strong></p>", "Click **Save**")]
    [InlineData("<p>Click <b>Save</b> and <em>wait</em>, <i>really</i></p>", "Click **Save** and *wait*, *really*")]
    [InlineData("<p>Open<strong> Settings </strong>now</p>", "Open **Settings** now")]
    [InlineData("<p><s>Old</s> <u>new</u></p>", "~~Old~~ new")]
    [InlineData("<p>One</p><p>Two</p>", "One\n\nTwo")]
    [InlineData("<p>Line one<br>Line two</p>", "Line one\\\nLine two")]
    [InlineData("<p>Trailing break<br></p>", "Trailing break")]
    [InlineData("<p>  lots   of\n spaces </p>", "lots of spaces")]
    [InlineData("Bare text", "Bare text")]
    public void Formats_text(string? html, string expected) => HtmlToMarkdown.Convert(html).Should().Be(expected);

    [Theory]
    [InlineData("<p>Use *stars* and _underscores_</p>", "Use \\*stars\\* and \\_underscores\\_")]
    [InlineData("<p>[not a link](https://evil.example)</p>", "\\[not a link\\](https://evil.example)")]
    [InlineData("<p>&lt;script&gt;alert(1)&lt;/script&gt;</p>", "\\<script>alert(1)\\</script>")]
    [InlineData("<p>`code` and \\ backslash</p>", "\\`code\\` and \\\\ backslash")]
    [InlineData("<p>a | b ~~c~~</p>", "a \\| b \\~\\~c\\~\\~")]
    [InlineData("<p>&amp;copy; is not ©, &amp;#169; neither; Tom &amp; Jerry</p>", "\\&copy; is not ©, \\&#169; neither; Tom & Jerry")]
    [InlineData("<p># Not a heading</p>", "\\# Not a heading")]
    [InlineData("<p>&gt; Not a quote</p>", "\\> Not a quote")]
    [InlineData("<p>- not a list</p>", "\\- not a list")]
    [InlineData("<p>+ not a list</p>", "\\+ not a list")]
    [InlineData("<p>2024. Not a list</p>", "2024\\. Not a list")]
    [InlineData("<p>1) Not a list</p>", "1\\) Not a list")]
    [InlineData("<p>===</p>", "\\===")]
    [InlineData("<p>Step one<br>- not a list<br># not a heading</p>", "Step one\\\n\\- not a list\\\n\\# not a heading")]
    [InlineData("<p>Ticket #42 costs 5 &gt; 4</p>", "Ticket #42 costs 5 > 4")]
    public void Escapes_what_would_be_markup(string html, string expected) => HtmlToMarkdown.Convert(html).Should().Be(expected);

    [Theory]
    [InlineData("<p>See <a href=\"https://example.com/a b(c)\">the docs</a></p>", "See [the docs](https://example.com/a%20b%28c%29)")]
    [InlineData("<p><a href=\"mailto:help@example.com\">Email us</a></p>", "[Email us](mailto:help@example.com)")]
    [InlineData("<p><a href=\"https://example.com\"></a></p>", "[https://example.com](https://example.com)")]
    [InlineData("<p><a href=\"javascript:alert(1)\">Click</a></p>", "Click")]
    [InlineData("<p><a>No address</a></p>", "No address")]
    [InlineData("<p><a href=\"https://example.com\">[brackets]</a></p>", "[\\[brackets\\]](https://example.com)")]
    public void Writes_links_only_for_safe_addresses(string html, string expected) => HtmlToMarkdown.Convert(html).Should().Be(expected);

    [Theory]
    [InlineData("<p>Run <code>npm ci</code></p>", "Run `npm ci`")]
    [InlineData("<p><code>a`b</code></p>", "``a`b``")]
    [InlineData("<p><code>`start</code></p>", "`` `start ``")]
    [InlineData("<pre>line 1\nline 2 *not bold*\n</pre>", "```\nline 1\nline 2 *not bold*\n```")]
    [InlineData("<pre>has ``` inside</pre>", "````\nhas ``` inside\n````")]
    public void Writes_code_verbatim(string html, string expected) => HtmlToMarkdown.Convert(html).Should().Be(expected);

    [Fact]
    public void Writes_lists_and_quotes()
    {
        HtmlToMarkdown.Convert("<ul><li>Apples</li><li>Pears</li></ul>").Should().Be("- Apples\n- Pears");
        HtmlToMarkdown.Convert("<ol><li>First</li><li>Second</li></ol>").Should().Be("1. First\n2. Second");
        HtmlToMarkdown.Convert("<ol><li>First<ul><li>Nested</li></ul></li><li>Second</li></ol>").Should().Be("1. First\n   - Nested\n2. Second");
        HtmlToMarkdown.Convert("<ul><li><p>Para one</p><p>Para two</p></li></ul>").Should().Be("- Para one\n\n  Para two");
        HtmlToMarkdown.Convert("<ul><li>- dash</li><li></li></ul>").Should().Be("- \\- dash");
        HtmlToMarkdown.Convert("<blockquote><p>Quoted</p><p>Twice</p></blockquote>").Should().Be("> Quoted\n>\n> Twice");
        HtmlToMarkdown.Convert("<p>Intro</p><ul><li>Item</li></ul><p>Outro</p>").Should().Be("Intro\n\n- Item\n\nOutro");
    }

    [Fact]
    public void Converts_what_the_sanitiser_keeps_from_a_hostile_paste()
    {
        var sanitised = new RichTextSanitizer().Sanitize(
            "<h1>Title</h1><p onclick=\"x()\">Click <img src=x onerror=alert(1)><strong>Go</strong><script>alert(2)</script></p><table><tr><td>cell</td></tr></table>");

        var markdown = HtmlToMarkdown.Convert(sanitised.Html);

        markdown.Should().Be("Title\n\nClick **Go**\n\ncell");
        markdown.Should().NotContain("<").And.NotContain("alert");
    }

    [Fact]
    public void Escape_leaves_ordinary_text_alone() =>
        HtmlToMarkdown.Escape("Open the Settings page, then choose Save (it's on the right).").Should().Be("Open the Settings page, then choose Save (it's on the right).");

    [Theory]
    [InlineData(
        "<p>Open.</p><div class=\"nabu-callout\" data-callout=\"warning\"><p>Save <em>first</em>.</p><p>Really.</p></div><p>Then go.</p>",
        "Open.\n\n> **Warning:** Save *first*.\n>\n> Really.\n\nThen go.")]
    [InlineData(
        "<div class=\"nabu-callout\" data-callout=\"tip\"><ul><li>One</li></ul></div>",
        "> **Tip:**\n>\n> - One")]
    public void EDT07_a_callout_in_a_steps_text_is_a_quote_that_starts_with_its_label(string html, string expected) =>
        HtmlToMarkdown.Convert(html, new Nabu.Infrastructure.Localization.NeutralStringLocalizer()).Should().Be(expected);
}
