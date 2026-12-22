using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// SEC-20 (ADR 0091): the honey traps, at <c>/w/{slug}/honeytraps</c>: which are set, who is blocked now and what was
/// triggered lately, and letting someone back in. They guard the whole server, so the page is for the Owners of the
/// server's workspace, like the failed sign-ins that match no account (ADR 0084). It does not exist for anyone else, nor
/// while honey traps are switched off.
/// </summary>
public sealed class HoneyTrapsModel(
    CurrentWorkspace current,
    ServerWorkspace server,
    AccessBlockService blocks,
    HoneyTrapRules rules,
    CloudflareStatus cloudflare,
    IOptions<HoneyTrapOptions> options,
    IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>The incidents shown, the latest.</summary>
    public const int Shown = 50;

    /// <summary>The blocked addresses shown, the latest.</summary>
    public const int ShownAddresses = 200;

    public HoneyTrapOptions Settings => options.Value;

    public IReadOnlyList<BlockedUser> Users { get; private set; } = [];

    public IReadOnlyList<BlockedAddress> Addresses { get; private set; } = [];

    /// <summary>How many addresses are blocked, shown or not.</summary>
    public int AddressCount { get; private set; }

    public IReadOnlyList<HoneyTrapIncidentView> Incidents { get; private set; } = [];

    /// <summary>How the last try to bring Cloudflare's list up to date went; null when there was none since the server started.</summary>
    public CloudflareStatus.Attempt? Cloudflare => cloudflare.Last;

    /// <summary>Each trap, and whether it is set: switched on, with bait if it needs some.</summary>
    public IEnumerable<(HoneyTrapKind Trap, bool IsSet)> Traps => Enum.GetValues<HoneyTrapKind>().Select(trap => (trap, rules.IsSet(trap)));

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await OwnerAsync(cancellationToken) is null)
        {
            return NotFound();
        }

        Users = await blocks.UsersAsync(cancellationToken);
        Addresses = await blocks.AddressesAsync(ShownAddresses, cancellationToken);
        AddressCount = await blocks.CountAddressesAsync(cancellationToken);
        Incidents = await blocks.IncidentsAsync(Shown, cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostUnblockAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await OwnerAsync(cancellationToken) is not { } session)
        {
            return NotFound();
        }

        if (await blocks.UnblockAsync([id], session.UserId, cancellationToken) is [var who])
        {
            TempData["StatusMessage"] = l["{0} is let back in.", who].Value;
        }
        else
        {
            TempData["ErrorMessage"] = l["That block has already ended."].Value;
        }

        return RedirectToPage();
    }

    private async Task<WorkspaceSession?> OwnerAsync(CancellationToken cancellationToken) =>
        rules.Enabled
        && await current.GetAsync(cancellationToken) is { } session
        && await server.IsOwnerAsync(session.WorkspaceId, session.Role, cancellationToken) ? session : null;
}
