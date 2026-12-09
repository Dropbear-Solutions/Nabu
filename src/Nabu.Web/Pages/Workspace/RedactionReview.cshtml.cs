using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Privacy;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// ADR 0075 (Review all): every screenshot in the workspace waiting for redaction review, guide by guide, for its Owners
/// and Admins (see the /Workspace folder policy), at <c>/w/{slug}/redaction/review</c>. Decisions go through the same
/// step service as the image editor's, with the admin's access to each guide checked again.
/// </summary>
public sealed class RedactionReviewModel(
    CurrentWorkspace current,
    NabuDbContext db,
    RedactionReviewService reviews,
    StepService steps,
    IPermissionService permissions,
    IStringLocalizer<SharedResource> l) : PageModel
{
    public RedactionReviewList List { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var (listed, more) = await reviews.AwaitingReviewAsync(session.WorkspaceId, guideId: null, cancellationToken);
        List = new RedactionReviewList(listed, more, ShowGuides: true, CanSeeOriginals: true);
        return Page();
    }

    /// <summary>Keep or remove one area, or keep every area of one screenshot.</summary>
    public async Task<IActionResult> OnPostDecideAsync(RedactionDecisionInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var outcome = await AccessAsync(session, input.GuideId, cancellationToken) is { } access
            ? await RedactionReviewActions.DecideAsync(db, steps, access, input, l, cancellationToken)
            : new RedactionDecisionOutcome(false, l["That step was deleted meanwhile."], StillPending: false);
        TempData[outcome.Saved ? "StatusMessage" : "ErrorMessage"] = outcome.Message;
        return Redirect(Request.Path + RedactionReviewActions.Fragment(input, outcome));
    }

    /// <summary>Keeps every area waiting for review in the screenshots the page lists.</summary>
    public async Task<IActionResult> OnPostKeepAllAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var (listed, _) = await reviews.AwaitingReviewAsync(session.WorkspaceId, guideId: null, cancellationToken);
        var accessible = new List<(GuideAccess, AwaitingReview)>();
        foreach (var guide in listed.GroupBy(s => s.GuideId))
        {
            if (await AccessAsync(session, guide.Key, cancellationToken) is { } access)
            {
                accessible.AddRange(guide.Select(s => (access, s)));
            }
        }

        var kept = await RedactionReviewActions.KeepAllAsync(db, steps, accessible, l, cancellationToken);
        TempData[kept.Changed == 0 ? "StatusMessage" : "ErrorMessage"] = RedactionReviewActions.KeptAllMessage(l, kept);
        return Redirect(Request.Path.ToString());
    }

    /// <summary>The admin's access to a guide of this workspace, if they can still edit it.</summary>
    private async Task<GuideAccess?> AccessAsync(WorkspaceSession session, Guid guideId, CancellationToken cancellationToken) =>
        await permissions.FindGuideAsync(guideId, session.UserId, cancellationToken) is { CanEdit: true } access && access.Guide.WorkspaceId == session.WorkspaceId
            ? access
            : null;
}
