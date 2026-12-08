using Nabu.Core.Guides;

namespace Nabu.UnitTests.Guides;

/// <summary>LIB-02: search input becomes plain words that cannot change the meaning of the database query.</summary>
public sealed class SearchTermsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"*\" () ~ & | ! - , ;")]
    [InlineData("%_[]\\")]
    public void Input_without_letters_or_digits_is_no_search(string? input)
    {
        SearchTerms.Parse(input).Should().BeEmpty();
        SearchTerms.Normalize(input).Should().BeEmpty();
    }

    [Theory]
    [InlineData("reset password", new[] { "reset", "password" })]
    [InlineData("  Reset   PASSWORD  ", new[] { "Reset", "PASSWORD" })]
    [InlineData("\"reset\" AND password*", new[] { "reset", "AND", "password" })]
    [InlineData("NEAR((reset, password), 2)", new[] { "NEAR", "reset", "password", "2" })]
    [InlineData("'; DROP TABLE Guides; --", new[] { "DROP", "TABLE", "Guides" })]
    [InlineData("50%_off [sale]", new[] { "50", "off", "sale" })]
    [InlineData("e-mail address", new[] { "e", "mail", "address" })]
    [InlineData("Ærøskøbing café naïve", new[] { "Ærøskøbing", "café", "naïve" })]
    [InlineData("经费 报销", new[] { "经费", "报销" })]
    public void Only_words_of_letters_and_digits_survive(string input, string[] expected) =>
        SearchTerms.Parse(input).Should().Equal(expected);

    [Fact]
    public void Repeated_words_are_kept_once_ignoring_case() =>
        SearchTerms.Parse("Invoice invoice INVOICE approve").Should().Equal("Invoice", "approve");

    [Fact]
    public void Long_input_is_limited_in_length_terms_and_word_size()
    {
        var words = string.Join(' ', Enumerable.Range(1, 20).Select(i => $"word{i}"));
        SearchTerms.Parse(words).Should().HaveCount(SearchTerms.MaxTerms);

        var huge = new string('a', 500);
        SearchTerms.Parse(huge).Should().ContainSingle().Which.Should().HaveLength(SearchTerms.MaxTermLength);

        var late = new string(' ', SearchTerms.MaxInputLength) + "hidden";
        SearchTerms.Parse(late).Should().BeEmpty("only the first characters are read");
    }

    [Fact]
    public void A_full_text_condition_is_a_quoted_prefix_term()
    {
        SearchTerms.ToPrefixCondition("passw").Should().Be("\"passw*\"");
        SearchTerms.ToPrefixCondition("café").Should().Be("\"café*\"");
    }

    [Theory]
    [InlineData("pass word")]
    [InlineData("pass\"word")]
    [InlineData("pass*")]
    public void A_full_text_condition_refuses_anything_but_a_parsed_word(string term) =>
        FluentActions.Invoking(() => SearchTerms.ToPrefixCondition(term)).Should().Throw<ArgumentException>();

    [Theory]
    [InlineData("invoice", "%invoice%")]
    [InlineData("50%", "%50\\%%")]
    [InlineData("a_b", "%a\\_b%")]
    [InlineData("[x]", "%\\[x]%")]
    [InlineData("c:\\temp", "%c:\\\\temp%")]
    public void A_like_pattern_escapes_wildcards(string term, string expected) =>
        SearchTerms.ToLikePattern(term).Should().Be(expected);
}
