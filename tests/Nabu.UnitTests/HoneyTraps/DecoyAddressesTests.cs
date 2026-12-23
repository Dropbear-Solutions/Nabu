using System.Net;
using Nabu.Core.HoneyTraps;

namespace Nabu.UnitTests.HoneyTraps;

/// <summary>SEC-20 (ADR 0091): which addresses are bait, and what a blocked address covers.</summary>
public sealed class DecoyAddressesTests
{
    private static readonly DecoyAddresses BuiltIn = new(DecoyAddresses.BuiltIn);

    [Theory]
    [InlineData("/.env")]
    [InlineData("/.ENV")]
    [InlineData("//.env")]
    [InlineData("/app/.env")]
    [InlineData("/.env.production")]
    [InlineData("/.git/config")]
    [InlineData("/wp-login.php")]
    [InlineData("/blog/wp-login.php")]
    [InlineData("/wp-admin")]
    [InlineData("/wp-admin/")]
    [InlineData("/wp-admin/setup-config.php")]
    [InlineData("/phpMyAdmin/index.php")]
    [InlineData("/vendor/phpunit/phpunit/src/Util/PHP/eval-stdin.php")]
    [InlineData("/actuator/env")]
    [InlineData("/appsettings.Production.json")]
    [InlineData("/backup-archive")]
    [InlineData("/backup-archive/2024.zip")]
    [InlineData("/api/v1/internal/users")]
    public void What_attackers_tools_ask_for_is_bait(string path) => BuiltIn.Contains(path).Should().BeTrue();

    [Theory]
    [InlineData("/")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("/admin")]
    [InlineData("/login")]
    [InlineData("/index.php")]
    [InlineData("/favicon.ico")]
    [InlineData("/robots.txt")]
    [InlineData("/sitemap.xml")]
    [InlineData("/apple-touch-icon.png")]
    [InlineData("/.well-known/change-password")]
    [InlineData("/.well-known/appspecific/com.chrome.devtools.json")]
    [InlineData("/autodiscover/autodiscover.xml")]
    [InlineData("/swagger")]
    [InlineData("/api/v1/guides")]
    [InlineData("/w/acme/environments")]
    public void What_people_and_browsers_ask_for_by_themselves_is_not(string? path) => BuiltIn.Contains(path).Should().BeFalse();

    [Fact]
    public void The_operators_own_are_bait_too()
    {
        var own = new DecoyAddresses(["/payroll/*", "*/secret-plans.docx"]);

        own.Contains("/payroll/2026").Should().BeTrue();
        own.Contains("/files/Secret-Plans.docx").Should().BeTrue();
        own.Contains("/payroll").Should().BeFalse();
        own.Contains("/.env").Should().BeFalse("only what it was given");
    }

    [Theory]
    [InlineData("/payroll/*", true)]
    [InlineData("*/.env", true)]
    [InlineData("payroll", false)]
    [InlineData("/*", false)]
    [InlineData("*", false)]
    [InlineData("/w/*", false)]
    [InlineData("", false)]
    public void A_pattern_that_would_catch_almost_anything_is_refused(string pattern, bool valid) =>
        (DecoyAddresses.Problem(pattern) is null).Should().Be(valid);

    [Fact]
    public void Every_built_in_pattern_is_one_an_operator_could_have_written() =>
        DecoyAddresses.BuiltIn.Select(DecoyAddresses.Problem).Should().OnlyContain(problem => problem == null);

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:ffff::9", "2001:db8:1:2::/64")]
    public void An_IPv6_visitor_is_their_whole_network(string address, string expected)
    {
        var network = VisitorNetwork.Of(IPAddress.Parse(address));

        network.ToString().Should().Be(expected);
        VisitorNetwork.TryParse(expected, out var read).Should().BeTrue();
        read.Should().Be(network);
        read.GetHashCode().Should().Be(network.GetHashCode());
    }

    [Theory]
    [InlineData("203.0.113.7/32", "203.0.113.7")]
    [InlineData(" 203.0.113.7 ", "203.0.113.7")]
    [InlineData("203.0.113.0/24", null)]
    [InlineData("2001:db8::/32", null)]
    [InlineData("someone@example.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_one_visitors_network_is_read(string? text, string? expected) =>
        (VisitorNetwork.TryParse(text, out var network) ? network.ToString() : null).Should().Be(expected);
}
