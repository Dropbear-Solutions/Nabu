using Microsoft.Extensions.Localization;
using Nabu.Core.HoneyTraps;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>SEC-20 (L10N-01): what the honey traps are called and what they caught, for the alerts and the honey traps page.</summary>
public static class HoneyTrapText
{
    public static string Name(this IStringLocalizer l, HoneyTrapKind trap)
    {
        ArgumentNullException.ThrowIfNull(l);
        return trap switch
        {
            HoneyTrapKind.DecoyAddress => l["Decoy address"],
            HoneyTrapKind.HiddenLink => l["Hidden link"],
            HoneyTrapKind.HiddenField => l["Hidden form field"],
            HoneyTrapKind.DecoyAccount => l["Decoy account"],
            HoneyTrapKind.DecoyToken => l["Decoy API token"],
            HoneyTrapKind.DecoyGuide => l["Decoy guide or page"],
            _ => trap.ToString(),
        };
    }

    /// <summary>What someone did to trigger the trap.</summary>
    public static string WhatHappened(this IStringLocalizer l, HoneyTrapKind trap)
    {
        ArgumentNullException.ThrowIfNull(l);
        return trap switch
        {
            HoneyTrapKind.DecoyAddress => l["Someone asked for an address that Nabu does not have and that attackers' tools look for."],
            HoneyTrapKind.HiddenLink => l["Something followed a link that people cannot see and that robots.txt tells crawlers to leave alone."],
            HoneyTrapKind.HiddenField => l["A form was sent with a field filled in that people cannot see, as bots do."],
            HoneyTrapKind.DecoyAccount => l["Someone used an email address that was planted as bait and that no account has."],
            HoneyTrapKind.DecoyToken => l["Someone called the API with a token that was planted as bait and never worked."],
            HoneyTrapKind.DecoyGuide => l["Someone opened a guide or page that was planted as bait."],
            _ => trap.ToString(),
        };
    }

    /// <summary>Why nobody, or not everybody, was blocked; null when nothing held the trap back.</summary>
    public static string? WhyNot(this IStringLocalizer l, HoneyTrapRestraint restraint)
    {
        ArgumentNullException.ThrowIfNull(l);
        return restraint switch
        {
            HoneyTrapRestraint.AlertOnly => l["This trap only sends alerts."].Value,
            HoneyTrapRestraint.NeverBlocked => l["They are on the list of those who are never blocked."].Value,
            HoneyTrapRestraint.LocalAddress => l["The address is on a private network or is a proxy's, so blocking it could shut everybody out."].Value,
            HoneyTrapRestraint.FollowedLink => l["A link on some page led them there, so it may not have been their own doing."].Value,
            HoneyTrapRestraint.NobodyKnown => l["Nobody was signed in, and this trap blocks accounts only."].Value,
            _ => null,
        };
    }
}
