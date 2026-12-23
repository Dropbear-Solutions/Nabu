using Microsoft.EntityFrameworkCore;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Web.Accounts;

namespace Nabu.Web.HoneyTraps;

/// <summary>
/// SEC-20: marks what opens the guide in its <c>{guideId}</c> route value, or the page in <c>{pageId}</c>: its viewer,
/// editor, print view, exports and API address. Browsing the library, which loads its thumbnail, does not.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class OpensItemAttribute : Attribute;

/// <summary>
/// SEC-20 (ADR 0091): the traps that are addresses. A request that nothing in Nabu answers is checked against the hidden
/// link and the decoy addresses; one that opens a guide or page, against those planted as bait. It runs once the
/// visitor is known and before authorisation, so bait works on someone who may not see it too. A visitor who is blocked
/// gets the refusal at once; for anyone else the request goes on as if nothing had happened.
/// </summary>
internal sealed partial class HoneyTrapMiddleware(
    RequestDelegate next,
    HoneyTrapRules rules,
    HoneyTrapService traps,
    HoneyTrapVisits visits,
    HiddenLinks links,
    ILogger<HoneyTrapMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (rules.Enabled && await FindTrapAsync(context) is { } visit)
        {
            var outcome = await traps.TriggerAsync(visit);
            if (outcome.Blocked)
            {
                await BlockedVisitors.WriteAsync(context, outcome);
                return;
            }
        }

        await next(context);
    }

    private async Task<HoneyTrapVisit?> FindTrapAsync(HttpContext context)
    {
        var visit = context.GetEndpoint() is not { } endpoint ? NothingThere(context)
            : endpoint.Metadata.GetMetadata<OpensItemAttribute>() is not null ? await DecoyGuideAsync(context)
            : null;
        if (visit is not null && HoneyTrapVisits.OriginOf(context.Request) == VisitOrigin.Unknowing)
        {
            LogUnknowing(visit.Trap);
            return null;
        }

        return visit;
    }

    /// <summary>An address that nothing in Nabu answers: the link hidden on this visitor's own pages, or a decoy.</summary>
    private HoneyTrapVisit? NothingThere(HttpContext context)
    {
        if (rules.IsSet(HoneyTrapKind.HiddenLink) && links.IsFollowed(context))
        {
            // The rest of the address is the visitor's name, encrypted: no use to anyone who reads of it.
            return visits.From(context, HoneyTrapKind.HiddenLink, DecoyAddresses.BaitFolder + "/…");
        }

        if (!rules.IsDecoyAddress(context.Request.Path.Value))
        {
            return null;
        }

        var asked = context.Request.Path + context.Request.QueryString.ToString();
        return visits.From(context, HoneyTrapKind.DecoyAddress, asked, followedLink: HoneyTrapVisits.OriginOf(context.Request) == VisitOrigin.FollowedLink);
    }

    /// <summary>A planted guide or page, opened by someone signed in who is not the one it belongs to.</summary>
    private async Task<HoneyTrapVisit?> DecoyGuideAsync(HttpContext context)
    {
        if (context.User.FindUserId() is not { } userId || !rules.IsSet(HoneyTrapKind.DecoyGuide))
        {
            return null;
        }

        var db = context.RequestServices.GetRequiredService<NabuDbContext>();
        var item = IdIn(context, "guideId") is { } guideId && rules.IsDecoyGuide(guideId)
                ? await db.Guides.AsNoTracking().Where(g => g.Id == guideId).Select(g => new { g.OwnerId, g.Title }).SingleOrDefaultAsync(context.RequestAborted)
            : IdIn(context, "pageId") is { } pageId && rules.IsDecoyGuide(pageId)
                ? await db.Pages.AsNoTracking().Where(p => p.Id == pageId).Select(p => new { p.OwnerId, p.Title }).SingleOrDefaultAsync(context.RequestAborted)
            : null;

        // From the library it is a link on Nabu's own page like any other; from another site someone may have sent them.
        return item is null || item.OwnerId == userId ? null
            : visits.From(context, HoneyTrapKind.DecoyGuide, item.Title, followedLink: context.Request.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site");
    }

    private static Guid? IdIn(HttpContext context, string name) => Guid.TryParse(context.GetRouteValue(name) as string, out var id) ? id : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "A visitor's browser touched the honey trap {Trap} without their knowing, for another site's page or ahead of time; nobody was blocked for it")]
    private partial void LogUnknowing(HoneyTrapKind trap);
}
