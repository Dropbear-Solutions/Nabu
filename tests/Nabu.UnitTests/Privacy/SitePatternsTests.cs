using Microsoft.Extensions.Localization;
using Nabu.Core.Privacy;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Privacy;

namespace Nabu.UnitTests.Privacy;

/// <summary>
/// CAP-16 (ADR 0046): blocked and allowed sites are a host, or <c>*.</c> and a host for it and every host under it.
/// The extension's own tests (<c>src/extension/test/shared/sites.test.ts</c>) use the same cases, so the server and the
/// extension read a site the same way.
/// </summary>
public sealed class SitePatternsTests
{
    private static readonly IStringLocalizer L = new NeutralStringLocalizer();

    [Theory]
    [InlineData("bank.example", "bank.example")]
    [InlineData("  Bank.Example  ", "bank.example")]
    [InlineData("*.bank.example", "*.bank.example")]
    [InlineData("*.Bank.Example.", "*.bank.example")]
    [InlineData("https://bank.example/login?next=1", "bank.example")]
    [InlineData("https://*.bank.example/login", "*.bank.example")]
    [InlineData("bank.example:8443", "bank.example")]
    [InlineData("http://192.168.1.10:8080/", "192.168.1.10")]
    [InlineData("[::1]", "[::1]")]
    [InlineData("localhost", "localhost")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [InlineData("*.bücher.example", "*.xn--bcher-kva.example")]
    public void A_site_is_kept_as_its_host(string typed, string pattern)
    {
        SitePatterns.TryNormalize(typed, out var normalized).Should().BeTrue();
        normalized.Should().Be(pattern);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("*")]
    [InlineData("*.")]
    [InlineData("bank.*.example")]
    [InlineData("ba nk.example")]
    [InlineData("bank_example.com")]
    [InlineData("-bank.example")]
    [InlineData("*.192.168.1.10")]
    [InlineData("ftp://bank.example")]
    [InlineData("user@bank.example")]
    public void Anything_else_is_not_a_site(string typed) => SitePatterns.TryNormalize(typed, out _).Should().BeFalse();

    [Theory]
    [InlineData("*.bank.example", "bank.example", true)]
    [InlineData("*.bank.example", "www.bank.example", true)]
    [InlineData("*.bank.example", "a.b.bank.example", true)]
    [InlineData("*.bank.example", "notbank.example", false)]
    [InlineData("*.bank.example", "bank.example.evil.test", false)]
    [InlineData("bank.example", "bank.example", true)]
    [InlineData("bank.example", "BANK.EXAMPLE", true)]
    [InlineData("bank.example", "www.bank.example", false)]
    [InlineData("[::1]", "[::1]", true)]
    public void A_pattern_matches_its_host_and_with_a_wildcard_every_host_under_it(string pattern, string host, bool matches) =>
        SitePatterns.Matches(pattern, host).Should().Be(matches);

    [Theory]
    [InlineData(RedactionRuleKind.BlockedSite)]
    [InlineData(RedactionRuleKind.AllowedSite)]
    public void A_site_rule_is_stored_as_its_pattern_or_refused_with_an_example(RedactionRuleKind kind)
    {
        RedactionChecks.CheckValue(kind, " https://*.Bank.Example/login ", L).Should().Be(("*.bank.example", (string?)null));
        var example = "Enter a site such as bank.example, or *.bank.example for it and every site under it.";
        RedactionChecks.CheckValue(kind, "bank.*.example", L).Should().Be(((string?)null, example));
        RedactionChecks.CheckValue(kind, "  ", L).Should().Be(((string?)null, example));
        RedactionChecks.CheckValue(kind, "bank\n.example", L).Error.Should().Be("Remove the line breaks and other control characters.");
        RedactionChecks.TryParseKind(kind.ToString().ToLowerInvariant(), out var parsed).Should().BeTrue();
        parsed.Should().Be(kind);
    }
}
