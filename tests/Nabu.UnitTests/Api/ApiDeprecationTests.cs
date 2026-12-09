using Microsoft.AspNetCore.Http;
using Nabu.Web.Endpoints;

namespace Nabu.UnitTests.Api;

/// <summary>
/// EXT-02 (ADR 0064, docs/api-versioning.md): a deprecated call answers with <c>Deprecation</c> (RFC 9745) and a
/// <c>Link</c> to its replacement; once an end is set, with <c>Sunset</c> (RFC 8594, an HTTP date) and a link to the
/// policy as well. Version 1 has no end yet, so its deprecated calls send no <c>Sunset</c>.
/// </summary>
public sealed class ApiDeprecationTests
{
    [Fact]
    public void A_deprecated_call_with_an_end_sends_sunset_as_an_http_date()
    {
        var guideId = Guid.NewGuid();
        var http = new DefaultHttpContext();
        http.Request.RouteValues["guideId"] = guideId;

        ApiDocument.AddHeaders(http, new ApiDeprecation(new DateOnly(2026, 12, 8), "/api/v1/guides/{guideId}/access", new DateOnly(2028, 1, 1)));

        // Worked out apart from Nabu, with Python's email.utils.formatdate and calendar.timegm.
        http.Response.Headers["Deprecation"].ToString().Should().Be("@1796688000");
        http.Response.Headers["Sunset"].ToString().Should().Be("Sat, 01 Jan 2028 00:00:00 GMT");
        http.Response.Headers["Link"].Should().Equal(
            $"</api/v1/guides/{guideId}/access>; rel=\"successor-version\"",
            "</developers/api>; rel=\"sunset\"; type=\"text/html\"");
    }

    [Fact]
    public void Version_1_has_no_end_yet_so_its_deprecated_calls_send_no_sunset()
    {
        ApiVersions.Version1Sunset.Should().BeNull("version 1 ends only after /api/v2 has run beside it for twelve months");
        var http = new DefaultHttpContext();

        ApiDocument.AddHeaders(http, new ApiDeprecation(new DateOnly(2026, 12, 8), "/api/v1/guides/{guideId}/access", ApiVersions.Version1Sunset));

        http.Response.Headers.ContainsKey("Sunset").Should().BeFalse();
        http.Response.Headers["Link"].Should().Equal("</api/v1/guides/{guideId}/access>; rel=\"successor-version\"");
    }
}
