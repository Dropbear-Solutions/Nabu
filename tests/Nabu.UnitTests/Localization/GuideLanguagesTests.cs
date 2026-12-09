using Nabu.Core.Guides;

namespace Nabu.UnitTests.Localization;

/// <summary>L10N-03: a guide's or page's language is a culture .NET knows, stored by its canonical name.</summary>
public sealed class GuideLanguagesTests
{
    [Theory]
    [InlineData("en", "en")]
    [InlineData("en-GB", "en-GB")]
    [InlineData("pt-br", "pt-BR")]
    [InlineData(" fr ", "fr")]
    [InlineData("FI-fi", "fi-FI")]
    public void A_known_culture_is_kept_by_its_canonical_name(string given, string stored) =>
        GuideLanguages.Normalize(given).Should().Be(stored);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a language")]
    [InlineData("xx-QQ")]
    [InlineData("en_GB<script>")]
    public void Anything_else_is_refused(string? given) =>
        GuideLanguages.Normalize(given).Should().BeNull();

    [Fact]
    public void A_name_longer_than_the_column_is_refused() =>
        GuideLanguages.Normalize(new string('a', GuideLanguages.MaxLength + 1)).Should().BeNull();

    [Fact]
    public void An_unknown_profile_language_falls_back_to_English()
    {
        GuideLanguages.For("de-DE").Should().Be("de-DE");
        GuideLanguages.For("xx-QQ").Should().Be(GuideLanguages.Default);
        GuideLanguages.For(null).Should().Be("en");
    }
}
