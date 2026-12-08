using Nabu.Web.Accounts;

namespace Nabu.UnitTests.Accounts;

/// <summary>SEC-09: codes are only sent to exact, absolute redirect URIs the administrator configured.</summary>
public sealed class ExtensionClientOptionsTests
{
    [Theory]
    [InlineData("https://abcdefghijklmnopabcdefghijklmnop.chromiumapp.org/", true)]
    [InlineData("https://0123456789abcdef.extensions.allizom.org/", true)]
    [InlineData("http://localhost:8400/callback", true)]
    [InlineData("http://127.0.0.1:8400/", true)]
    [InlineData("http://[::1]:8400/", true)]
    [InlineData("http://extension.example.com/", false)]
    [InlineData("https://example.com/#fragment", false)]
    [InlineData("https://user:pass@example.com/", false)]
    [InlineData("/relative", false)]
    [InlineData("chrome-extension://abcdefghijklmnop/", false)]
    [InlineData("", false)]
    public void Redirect_uris_must_be_https_or_loopback(string uri, bool allowed) =>
        ExtensionClientOptionsValidator.IsAllowed(uri).Should().Be(allowed);

    [Fact]
    public void Invalid_redirect_uris_stop_the_server_starting()
    {
        var result = new ExtensionClientOptionsValidator().Validate(null, new ExtensionClientOptions { RedirectUris = ["https://ok.chromiumapp.org/", "http://evil.example.com/"] });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("http://evil.example.com/");
    }
}
