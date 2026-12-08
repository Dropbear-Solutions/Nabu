using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Configuration;
using Nabu.Web.Configuration;
using Nabu.Web.Security;

namespace Nabu.UnitTests.Configuration;

/// <summary>SEC-10: visitors who reach the proxy over plain HTTP are sent to the https address.</summary>
public sealed class RequireHttpsTests
{
    [Fact]
    public async Task Plain_http_reported_by_the_trusted_proxy_is_redirected_to_PublicBaseUrl()
    {
        var context = await RunAsync("172.20.0.5", proto: "http", path: "/guides/1", query: "?q=a%20b", host: "evil.example");

        context.Response.StatusCode.Should().Be(StatusCodes.Status308PermanentRedirect);
        context.Response.Headers.Location.ToString().Should().Be("https://nabu.example.com/sub/guides/1?q=a%20b", "the target comes from PublicBaseUrl, never the Host header");
    }

    [Theory]
    [InlineData("/api/v1/guides")]
    [InlineData("/connect/token")]
    [InlineData("/connect/revoke")]
    public async Task Plain_http_calls_to_the_api_and_token_endpoints_are_refused_not_redirected(string path)
    {
        // NFR-09 (ADR 0073, ASVS 4.1.2).
        var context = await RunAsync("172.20.0.5", proto: "http", path: path);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        context.Response.Headers.Location.ToString().Should().BeEmpty();
        context.Response.ContentType.Should().StartWith("application/problem+json");
        context.Items.Should().NotContainKey("served");
    }

    [Fact]
    public async Task Https_through_the_proxy_is_served()
    {
        var context = await RunAsync("172.20.0.5", proto: "https", path: "/guides/1");
        context.Items.Should().ContainKey("served");
    }

    [Fact]
    public async Task Requests_that_did_not_come_through_a_trusted_proxy_are_served_so_nothing_loops()
    {
        (await RunAsync("172.20.0.5", proto: null, path: "/health/live")).Items.Should().ContainKey("served", "the Docker health check calls the container directly");
        (await RunAsync("10.9.9.9", proto: "http", path: "/")).Items.Should().ContainKey("served", "headers from an untrusted address are ignored");
    }

    [Fact]
    public async Task Development_on_localhost_is_not_redirected()
    {
        var context = await RunAsync("172.20.0.5", proto: "http", path: "/", publicBaseUrl: "http://localhost:5000");
        context.Items.Should().ContainKey("served");
    }

    private static async Task<HttpContext> RunAsync(string remote, string? proto, string path, string query = "", string host = "nabu.example.com", string publicBaseUrl = "https://nabu.example.com/sub")
    {
        var proxy = new ProxyOptions { Mode = ProxyMode.Nginx, AutoDetectNetworks = false, KnownNetworks = ["172.20.0.0/16"] };
        var forwarded = new ForwardedHeadersOptions();
        new ForwardedHeadersSetup(Options.Create(proxy), NullLogger<ForwardedHeadersSetup>.Instance).Configure(forwarded);

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Request.Scheme = "http";
        context.Request.Host = new HostString(host);
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        if (proto is not null)
        {
            context.Request.Headers["X-Forwarded-Proto"] = proto;
        }

        var urls = new PublicUrls(Options.Create(new PublicUrlOptions { PublicBaseUrl = publicBaseUrl }));
        var requireHttps = new RequireHttpsMiddleware(c => { c.Items["served"] = true; return Task.CompletedTask; }, urls);
        var pipeline = new ForwardedHeadersMiddleware(requireHttps.InvokeAsync, NullLoggerFactory.Instance, Options.Create(forwarded));
        await pipeline.Invoke(context);
        return context;
    }
}
