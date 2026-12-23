using Microsoft.AspNetCore.Identity;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): email addresses the operator planted where only an intruder finds them. Someone who signs in with one,
/// or asks to reset its password, gets the same answer as for any address without an account; it is their next request
/// that is refused. An address that belongs to an account after all is never bait.
/// </summary>
public sealed class DecoyAccounts(HoneyTrapRules rules, UserManager<NabuUser> users, HoneyTrapVisits visits, HoneyTrapService traps)
{
    public async Task CheckAsync(HttpContext context, string email)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(email);
        if (rules.IsDecoyAccount(email) && await users.FindByEmailAsync(email.Trim()) is null)
        {
            await traps.TriggerAsync(visits.From(context, HoneyTrapKind.DecoyAccount, email.Trim()));
        }
    }
}
