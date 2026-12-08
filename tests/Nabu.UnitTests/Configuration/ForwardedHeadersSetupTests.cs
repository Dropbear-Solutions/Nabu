using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Web.Configuration;

namespace Nabu.UnitTests.Configuration;

/// <summary>DEP-18: forwarded headers are trusted only from the proxy networks.</summary>
public sealed class ForwardedHeadersSetupTests
{
    [Fact]
    public async Task Cloudflare_mode_reads_client_ip_from_cf_connecting_ip_when_sent_by_a_trusted_proxy()
    {
        var context = await RunAsync(ProxyMode.Cloudflare, remote: "172.20.0.5", headers: new()
        {
            ["CF-Connecting-IP"] = "203.0.113.9",
            ["X-Forwarded-For"] = "198.51.100.77",
            ["X-Forwarded-Proto"] = "https",
        });

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("203.0.113.9"));
        context.Request.Scheme.Should().Be("https");
    }

    [Fact]
    public async Task Nginx_mode_reads_the_last_x_forwarded_for_hop()
    {
        var context = await RunAsync(ProxyMode.Nginx, remote: "172.20.0.5", headers: new()
        {
            ["X-Forwarded-For"] = "198.51.100.1, 203.0.113.7",
            ["X-Forwarded-Proto"] = "https",
        });

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("203.0.113.7"));
        context.Request.Scheme.Should().Be("https");
    }

    [Theory]
    [InlineData(ProxyMode.Cloudflare)]
    [InlineData(ProxyMode.Nginx)]
    public async Task Ignores_forwarded_headers_from_untrusted_addresses(ProxyMode mode)
    {
        var context = await RunAsync(mode, remote: "10.9.9.9", headers: new()
        {
            ["CF-Connecting-IP"] = "203.0.113.9",
            ["X-Forwarded-For"] = "203.0.113.9",
            ["X-Forwarded-Proto"] = "https",
        });

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("10.9.9.9"));
        context.Request.Scheme.Should().Be("http");
    }

    [Fact]
    public async Task None_mode_ignores_forwarded_headers()
    {
        var context = await RunAsync(ProxyMode.None, remote: "172.20.0.5", headers: new()
        {
            ["X-Forwarded-For"] = "203.0.113.9",
            ["X-Forwarded-Proto"] = "https",
        });

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("172.20.0.5"));
        context.Request.Scheme.Should().Be("http");
    }

    [Theory]
    [InlineData("172.20.5.9", 16, "172.20.0.0")]
    [InlineData("10.1.2.3", 8, "10.0.0.0")]
    [InlineData("192.168.10.77", 24, "192.168.10.0")]
    [InlineData("fd00:1:2:3::9", 64, "fd00:1:2:3::")]
    public void Masks_addresses_to_their_network(string address, int prefix, string expected) =>
        ForwardedHeadersSetup.Mask(IPAddress.Parse(address), prefix).Should().Be(IPAddress.Parse(expected));

    [Fact]
    public void Invalid_known_network_fails_validation()
    {
        var options = new ProxyOptions { KnownNetworks = ["not-a-network"] };
        options.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(options)).Should().NotBeEmpty();
    }

    private static async Task<HttpContext> RunAsync(ProxyMode mode, string remote, Dictionary<string, string> headers)
    {
        var proxy = new ProxyOptions { Mode = mode, AutoDetectNetworks = false, KnownNetworks = ["172.20.0.0/16"] };
        var forwarded = new ForwardedHeadersOptions();
        new ForwardedHeadersSetup(Options.Create(proxy), NullLogger<ForwardedHeadersSetup>.Instance).Configure(forwarded);

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Request.Scheme = "http";
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        var middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(forwarded));
        await middleware.Invoke(context);
        return context;
    }
}
