using Nabu.Core.Guides;
using Nabu.Core.Library;

namespace Nabu.UnitTests.Library;

/// <summary>
/// GUI-01 (ADR 0076): the browser extension's side panel asks for the guides of a site with its host name or with the
/// page's address, as the person chose; the server reads either.
/// </summary>
public sealed class GuideSiteTests
{
    [Theory]
    [InlineData("app.example.com", "app.example.com", null)]
    [InlineData("  APP.Example.com. ", "app.example.com", null)]
    [InlineData("app.example.com/expenses", "app.example.com", null)]
    [InlineData("bücher.example", "xn--bcher-kva.example", null)]
    [InlineData("10.0.0.7", "10.0.0.7", null)]
    [InlineData("https://app.example.com/expenses/new", "app.example.com", "https://app.example.com/expenses/new")]
    [InlineData("https://App.Example.com/expenses/new?id=7#top", "app.example.com", "https://app.example.com/expenses/new")]
    [InlineData("https://app.example.com", "app.example.com", "https://app.example.com/")]
    [InlineData("http://app.example.com:8080/a%20b", "app.example.com", "http://app.example.com:8080/a%20b")]
    [InlineData("https://app.example.com:443/x", "app.example.com", "https://app.example.com/x")]
    public void A_host_name_or_a_page_address_names_the_site(string value, string host, string? page)
    {
        GuideSite.TryParse(value, out var site).Should().BeTrue();
        site!.Host.Should().Be(host);
        site.Page.Should().Be(page);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("*.example.com")]
    [InlineData("https://*.example.com/")]
    [InlineData("ftp://files.example.com/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user:secret@app.example.com/")]
    [InlineData("not a host")]
    public void Anything_else_is_refused(string? value) =>
        GuideSite.TryParse(value, out _).Should().BeFalse();

    [Fact]
    public void Addresses_longer_than_a_step_keeps_are_refused() =>
        GuideSite.TryParse("https://app.example.com/" + new string('a', 2100), out _).Should().BeFalse();

    [Theory]
    [InlineData("https://App.Example.com/claims?id=7", "app.example.com")]
    [InlineData("http://app.example.com:8080/x", "app.example.com")]
    [InlineData("https://app.example.com", "app.example.com")]
    [InlineData("https://app.example.com?q=1", "app.example.com")]
    [InlineData("https://app.example.com#top", "app.example.com")]
    [InlineData("about:blank", null)]
    [InlineData(null, null)]
    public void A_step_s_host_is_what_follows_the_scheme_up_to_the_port_or_path(string? pageUrl, string? host) =>
        StepPageHost.Of(pageUrl).Should().Be(host);
}
