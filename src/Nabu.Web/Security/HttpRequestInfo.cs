using Nabu.Infrastructure.Events;
using Nabu.Web.Accounts;

namespace Nabu.Web.Security;

/// <summary>
/// ADM-04: who made the current request and from where. The address is the client's (after the forwarded headers of
/// a trusted proxy, DEP-18), so the audit log shows the person's address rather than the proxy's.
/// </summary>
internal sealed class HttpRequestInfo(IHttpContextAccessor accessor) : IRequestInfo
{
    public Guid? UserId => accessor.HttpContext?.User.FindUserId();

    public string? ClientIp
    {
        get
        {
            var address = accessor.HttpContext?.Connection.RemoteIpAddress;
            return address is null ? null : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        }
    }

    public string? UserAgent => accessor.HttpContext?.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null;
}
