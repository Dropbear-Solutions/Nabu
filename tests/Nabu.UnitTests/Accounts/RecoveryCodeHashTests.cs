using Nabu.Infrastructure.Identity;

namespace Nabu.UnitTests.Accounts;

/// <summary>NFR-09 (ADR 0073, ASVS 6.5.2): a recovery code's stored form.</summary>
public sealed class RecoveryCodeHashTests
{
    [Fact]
    public void A_code_is_stored_salted_and_matches_ignoring_case_and_spaces()
    {
        var first = RecoveryCodeHash.Hash("AB12C-DE34F");
        var second = RecoveryCodeHash.Hash("AB12C-DE34F");

        first.Should().StartWith(RecoveryCodeHash.Prefix).And.NotBe(second, "each hash has its own salt").And.NotContain("AB12C");
        RecoveryCodeHash.IsHash(first).Should().BeTrue();
        RecoveryCodeHash.Matches(first, " ab12c-de34f ").Should().BeTrue();
        RecoveryCodeHash.Matches(second, "AB12C-DE34F").Should().BeTrue();
        RecoveryCodeHash.Matches(first, "AB12C-DE34E").Should().BeFalse();
    }

    [Theory]
    [InlineData("p1$")]
    [InlineData("p1$not base64$at all")]
    [InlineData("p1$AAAA")]
    public void A_damaged_hash_matches_nothing(string stored) =>
        RecoveryCodeHash.Matches(stored, "AB12C-DE34F").Should().BeFalse();

    [Fact]
    public void A_code_stored_before_v1_0_is_compared_as_it_is()
    {
        RecoveryCodeHash.IsHash("AB12C-DE34F").Should().BeFalse();
        RecoveryCodeHash.Matches("AB12C-DE34F", "ab12c-de34f").Should().BeTrue();
        RecoveryCodeHash.Matches("AB12C-DE34F", "AB12C-DE34").Should().BeFalse();
    }
}
