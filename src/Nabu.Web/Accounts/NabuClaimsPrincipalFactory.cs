using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>Adds the display name, culture and time zone to the cookie so pages need no extra query.</summary>
internal sealed class NabuClaimsPrincipalFactory(UserManager<NabuUser> users, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<NabuUser>(users, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(NabuUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(NabuClaimTypes.DisplayName, user.DisplayName));
        identity.AddClaim(new Claim(NabuClaimTypes.Culture, user.Culture));
        identity.AddClaim(new Claim(NabuClaimTypes.TimeZone, user.TimeZone));
        identity.AddClaim(new Claim(NabuClaimTypes.ColourMode, user.ColourMode.ToString()));
        return identity;
    }
}
