using System.Net;
using Microsoft.AspNetCore.Http;
using Nabu.Web.Security;

namespace Nabu.UnitTests.Security;

/// <summary>SEC-11: rate-limit partitions are per client address; IPv6 clients are grouped by /64.</summary>
public sealed class RateLimitsTests
{
    [Theory]
    [InlineData("203.0.113.5", "203.0.113.5")]
    [InlineData("::ffff:203.0.113.5", "203.0.113.5")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:ffff::1", "2001:db8:1:2::/64")]
    [InlineData(null, "unknown")]
    public void Client_keys(string? address, string expected)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = address is null ? null : IPAddress.Parse(address);

        RateLimits.ClientKey(context).Should().Be(expected);
    }
}
