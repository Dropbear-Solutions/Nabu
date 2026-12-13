using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Web.Endpoints;
using Nabu.Web.Pages.Guides;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Links;

/// <summary>
/// SHR-06 (ADR 0060): a guide shown inside another site, through its share link. Only the sites the workspace's admins
/// list, and those listed for the link itself (ADR 0075), may frame it (<c>frame-ancestors</c>), and only a link anyone
/// can open without a password shows the guide: sign-in and password cookies do not reach a page inside another site,
/// so for any other link the frame says so and opens the link in a new tab. Nothing about the visitor is used: the
/// page is the same for everyone. A reading is counted anonymously (ANL-01, ADR 0063). ADR 0074: a page's link shows
/// the page the same way; guides on it show to nobody here, since nobody is signed in inside another site.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.ShareLink)]
public sealed class EmbedModel(SharingService sharing, NabuDbContext db, GuideReaders readers, Pages.PageContentBuilder pageBuilder, Nabu.Infrastructure.Analytics.ViewRecorder views, Workspaces.PageBrand brand) : PageModel
{
    public GuideContent? Guide { get; private set; }

    /// <summary>ADR 0074: the page a page's link shows.</summary>
    public Pages.PageContent? Document { get; private set; }

    /// <summary>What the link opens.</summary>
    public Core.Permissions.ItemType Type { get; private set; } = Core.Permissions.ItemType.Guide;

    /// <summary>The link's own page, for a guide this frame cannot show.</summary>
    public string LinkUrl { get; private set; } = string.Empty;

    [BindProperty(SupportsGet = true, Name = GuideModes.QueryName)]
    public string? ModeValue { get; set; }

    public GuideMode Mode => GuideModes.Parse(ModeValue);

    public async Task<IActionResult> OnGetAsync(string token, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        var link = await sharing.ResolveAsync(token, userId: null, isUnlocked: null, cancellationToken);
        if (link.Status == ShareLinkStatus.NotFound)
        {
            return NotFound();
        }

        brand.UseShared(link.WorkspaceId); // BRD-01 and BRD-04 (ADR 0066)
        // SHR-06 (ADR 0060 and 0075): the workspace's sites and the link's own may frame it, and no other.
        var sites = await db.Workspaces.AsNoTracking().Where(w => w.Id == link.WorkspaceId).Select(w => w.EmbedOrigins).SingleOrDefaultAsync(cancellationToken);
        var linkSites = await db.ShareLinks.AsNoTracking().Where(l => l.Id == link.LinkId).Select(l => l.EmbedOrigins).SingleOrDefaultAsync(cancellationToken);
        SecurityHeaders.AllowFraming(HttpContext, [.. (EmbedSites.Parse(sites) ?? []).Union(EmbedSites.Parse(linkSites) ?? [], StringComparer.Ordinal)]);
        LinkUrl = SharingService.LinkPath(token);
        Type = link.Type;
        if (link is { Status: ShareLinkStatus.Open, Access: LinkAccess.Anyone, Page: { } page })
        {
            // COL-04 (ADR 0074): as on the link's own page.
            Document = await pageBuilder.BuildForLinkAsync(page, token, userId: null, cancellationToken);
            if (Document.NotPublished)
            {
                return NotFound();
            }

            if (Document.Blocks.OfType<Pages.PageVideo>().Any(v => v.PlayerUrl is not null))
            {
                SecurityHeaders.AllowVideoPlayers(HttpContext);
            }

            // ANL-01 (ADR 0074): a page read inside another site counts as a guide does.
            await views.RecordAsync(Analytics.ViewRequests.From(HttpContext, page, userId: null, Core.Analytics.ViewSource.Embed), cancellationToken);
            return Page();
        }

        if (link is not { Status: ShareLinkStatus.Open, Access: LinkAccess.Anyone, Guide: { } guide })
        {
            return Page();
        }

        // COL-04: as on the link's own page, readers get the published version, and nothing before the first.
        if (await readers.ReadAsync(guide, seesDraft: false, cancellationToken) is not { } readable)
        {
            return NotFound();
        }

        Guide = await GuideContent.LoadAsync(db, guide, readable, (step, size) => SharedGuideEndpoints.StepImagePath(token, step.Id, size), cancellationToken) with
        {
            PrintUrl = GuidePrintEndpoints.SharedPrintPath(token),
        };

        // ANL-01 (ADR 0063): read inside another site; nobody is signed in there.
        await views.RecordAsync(Analytics.ViewRequests.From(HttpContext, guide, userId: null, Core.Analytics.ViewSource.Embed, Mode), cancellationToken);
        return Page();
    }
}
