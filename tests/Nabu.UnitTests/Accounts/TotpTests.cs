using System.Text;
using Nabu.Infrastructure.Identity;

namespace Nabu.UnitTests.Accounts;

/// <summary>SEC-03 (ADR 0036): authenticator codes as RFC 6238 defines them, and the keys apps are set up with.</summary>
public sealed class TotpTests
{
    /// <summary>The SHA-1 seed of RFC 6238, appendix B.</summary>
    private static readonly byte[] RfcKey = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59, "94287082")]
    [InlineData(1111111109, "07081804")]
    [InlineData(1111111111, "14050471")]
    [InlineData(1234567890, "89005924")]
    [InlineData(2000000000, "69279037")]
    [InlineData(20000000000, "65353130")]
    public void Codes_match_the_rfc_6238_test_vectors(long unixSeconds, string expected)
    {
        var step = Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));

        Totp.Code(RfcKey, step, digits: 8).Should().Be(expected);
        Totp.Code(RfcKey, step).Should().Be(expected[2..], "apps show the last six digits");
    }

    [Fact]
    public void A_code_is_accepted_within_one_step_either_side_and_only_once()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        var step = Totp.StepAt(now);

        Totp.Match(RfcKey, Totp.Code(RfcKey, step), now, null).Should().Be(step);
        Totp.Match(RfcKey, Totp.Code(RfcKey, step - 1), now, null).Should().Be(step - 1, "a phone a little behind still works");
        Totp.Match(RfcKey, Totp.Code(RfcKey, step + 1), now, null).Should().Be(step + 1);
        Totp.Match(RfcKey, Totp.Code(RfcKey, step - 2), now, null).Should().BeNull("a code a minute old has expired");
        Totp.Match(RfcKey, Totp.Code(RfcKey, step), now, step).Should().BeNull("a code already used is refused");
        Totp.Match(RfcKey, Totp.Code(RfcKey, step - 1), now, step).Should().BeNull("so is an earlier one");
        Totp.Match(RfcKey, Totp.Code(RfcKey, step + 1), now, step).Should().Be(step + 1, "the next one still works");
    }

    [Theory]
    [InlineData("123 456", "123456")]
    [InlineData("123-456", "123456")]
    [InlineData(" 123456 ", "123456")]
    [InlineData("12345", null)]
    [InlineData("1234567", null)]
    [InlineData("12a456", null)]
    [InlineData("١٢٣٤٥٦", null)]
    [InlineData(null, null)]
    public void Typed_codes_are_six_ascii_digits(string? typed, string? expected) =>
        Totp.Normalize(typed).Should().Be(expected);

    [Fact]
    public void Keys_are_base32_and_round_trip()
    {
        Totp.FromBase32("JBSWY3DPEHPK3PXP").Should().Equal([.. "Hello!"u8, 0xDE, 0xAD, 0xBE, 0xEF]);
        Totp.FromBase32("jbsw y3dp ehpk 3pxp").Should().Equal(Totp.FromBase32("JBSWY3DPEHPK3PXP"), "apps and people use lower case and spaces");
        Totp.FromBase32("NOT*BASE32").Should().BeNull();
        Totp.FromBase32(string.Empty).Should().BeNull();

        var key = Totp.NewKey();
        key.Should().MatchRegex("^[A-Z2-7]{32}$", "20 random bytes are 32 base32 characters");
        Totp.FromBase32(key).Should().HaveCount(20);
        Totp.NewKey().Should().NotBe(key);
    }
}
