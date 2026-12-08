using Nabu.Core.Comments;

namespace Nabu.UnitTests.Comments;

/// <summary>COL-01 and COL-02 (ADR 0040): the Markdown-lite of comments.</summary>
public sealed class MarkdownLiteTests
{
    private static readonly Guid Kim = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private static readonly Guid Lee = Guid.Parse("7c9e6679-7425-40de-944b-e07fc1f90ae7");

    [Fact]
    public void Paragraphs_line_breaks_and_lists()
    {
        MarkdownLite.ToHtml("First line\nsecond line\n\nNext paragraph").Should().Be("<p>First line<br>second line</p><p>Next paragraph</p>");
        MarkdownLite.ToHtml("Steps:\n- open the form\n* fill it in\n\n1. one\n2. two").Should()
            .Be("<p>Steps:</p><ul><li>open the form</li><li>fill it in</li></ul><ol><li>one</li><li>two</li></ol>");
    }

    [Fact]
    public void Bold_italic_code_and_links()
    {
        MarkdownLite.ToHtml("**Save** then *check* or _wait_, see `F5`").Should()
            .Be("<p><strong>Save</strong> then <em>check</em> or <em>wait</em>, see <code>F5</code></p>");
        MarkdownLite.ToHtml("Read [the policy](https://example.com/p?a=1&b=2) first").Should()
            .Be("<p>Read <a href=\"https://example.com/p?a=1&amp;b=2\" rel=\"noopener noreferrer nofollow\" target=\"_blank\">the policy</a> first</p>");
        MarkdownLite.ToHtml("Go to https://example.com/form.").Should()
            .Be("<p>Go to <a href=\"https://example.com/form\" rel=\"noopener noreferrer nofollow\" target=\"_blank\">https://example.com/form</a>.</p>", "the full stop ends the sentence, not the address");
        MarkdownLite.ToHtml("`**not bold**`").Should().Be("<p><code>**not bold**</code></p>", "nothing inside code is markup");
        MarkdownLite.ToHtml("2*3*4 and snake_case_name").Should().Be("<p>2*3*4 and snake_case_name</p>", "markers inside words are text");
    }

    [Theory]
    [InlineData("<script>alert(1)</script>", "<p>&lt;script&gt;alert(1)&lt;/script&gt;</p>")]
    [InlineData("<img src=x onerror=alert(1)>", "<p>&lt;img src=x onerror=alert(1)&gt;</p>")]
    [InlineData("[click](javascript:alert(1))", "<p>[click](javascript:alert(1))</p>")]
    [InlineData("[x](https://a.example/\"onmouseover=\"alert(1))", "<p>[x](<a href=\"https://a.example/\" rel=\"noopener noreferrer nofollow\" target=\"_blank\">https://a.example/</a>&quot;onmouseover=&quot;alert(1))</p>")]
    [InlineData("**<b>bold</b>**", "<p><strong>&lt;b&gt;bold&lt;/b&gt;</strong></p>")]
    [InlineData("@[<i>Eve</i>](user:0f8fad5b-d9cb-469f-a165-70867728950e)", "<p><span class=\"mention\" data-user-id=\"0f8fad5b-d9cb-469f-a165-70867728950e\">@&lt;i&gt;Eve&lt;/i&gt;</span></p>")]
    public void Everything_typed_is_text_unless_it_is_markup(string source, string html) =>
        MarkdownLite.ToHtml(source).Should().Be(html);

    [Fact]
    public void Mentions_show_the_current_name_and_are_listed_once()
    {
        var source = $"Thanks {MarkdownLite.Mention(Kim, "Kim [old name]")}, and {MarkdownLite.Mention(Lee, "Lee")} and {MarkdownLite.Mention(Kim, "Kim")}";
        source.Should().Contain("@[Kim (old name)](user:0f8fad5b-d9cb-469f-a165-70867728950e)", "brackets in a name cannot end the token early");
        MarkdownLite.MentionedUserIds(source).Should().Equal(Kim, Lee);
        MarkdownLite.ToHtml(source, id => id == Kim ? "Kim Park" : null).Should()
            .Contain("<span class=\"mention\" data-user-id=\"0f8fad5b-d9cb-469f-a165-70867728950e\">@Kim Park</span>")
            .And.Contain(">@Lee</span>", "an unknown person keeps the name written");
        MarkdownLite.MentionedUserIds("an email@[x](user:not-a-guid) is not a mention").Should().BeEmpty();
    }

    [Fact]
    public void Plain_text_for_emails()
    {
        var source = $"**Hi** {MarkdownLite.Mention(Kim, "Kim")}, see [the form](https://example.com) and `code`\n\n- one\n- two";
        MarkdownLite.ToPlainText(source, _ => "Kim Park").Should().Be("Hi @Kim Park, see the form and code\n• one\n• two");
        MarkdownLite.ToPlainText("one two three four five six", maxLength: 12).Should().Be("one two…");
        MarkdownLite.ToPlainText(null).Should().BeEmpty();
        MarkdownLite.ToHtml("   \n\n  ").Should().BeEmpty();
    }

    [Fact]
    public void Mentions_point_at_the_people_of_another_server_or_become_plain_text()
    {
        // EXP-08 (ADR 0051): an imported comment mentions the matched person here, or names someone not here.
        var here = Guid.Parse("7c9e6679-7425-40de-944b-e07fc1f90ae7");
        var source = $"Ask {MarkdownLite.Mention(Kim, "Kim")} or {MarkdownLite.Mention(Lee, "Lee")}";
        var remapped = MarkdownLite.RemapMentions(source, id => id == Kim ? here : null);
        remapped.Should().Be($"Ask {MarkdownLite.Mention(here, "Kim")} or @Lee");
        MarkdownLite.MentionedUserIds(remapped).Should().Equal(here);
    }
}
