using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Privacy;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Guides;

/// <summary>
/// ADR 0075 (Review all): every screenshot of a guide waiting for redaction review, at <c>/guides/{id}/redactions</c>,
/// with the areas the detectors blurred, so a reviewer keeps or removes them in one place rather than step by step in
/// the image editor; and Finish review. For people who can edit the guide, as the editor is.
/// </summary>
[Authorize(Policy = Policies.GuideEdit)]
public sealed class RedactionReviewModel(
    NabuDbContext db,
    RedactionReviewService reviews,
    StepService steps,
    IStringLocalizer<SharedResource> l) : PageModel
{
    public GuideAccess Access { get; private set; } = null!;

    public RedactionReviewList List { get; private set; } = null!;

    /// <summary>Something is blurred in the guide's screenshots that has not been drawn in yet, whether reviewed or not.</summary>
    public bool InReview { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetGuideAccess();
        var (listed, more) = await reviews.AwaitingReviewAsync(Access.Guide.WorkspaceId, Access.Guide.Id, cancellationToken);
        List = new RedactionReviewList(listed, more, ShowGuides: false, CanSeeOriginals: WorkspacePermissions.CanManageMembers(Access.Role));
        InReview = listed.Count > 0 || (await reviews.InReviewAsync(Access.Guide.Id, cancellationToken)).Count > 0;
    }

    /// <summary>Keep or remove one area, or keep every area of one screenshot.</summary>
    public async Task<IActionResult> OnPostDecideAsync(RedactionDecisionInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        Access = HttpContext.GetGuideAccess();
        var outcome = await RedactionReviewActions.DecideAsync(db, steps, Access, input, l, cancellationToken);
        TempData[outcome.Saved ? "StatusMessage" : "ErrorMessage"] = outcome.Message;
        return Redirect(Request.Path + RedactionReviewActions.Fragment(input, outcome));
    }

    /// <summary>Keeps every area waiting for review in the screenshots the page lists.</summary>
    public async Task<IActionResult> OnPostKeepAllAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetGuideAccess();
        var (listed, _) = await reviews.AwaitingReviewAsync(Access.Guide.WorkspaceId, Access.Guide.Id, cancellationToken);
        var kept = await RedactionReviewActions.KeepAllAsync(db, steps, listed.Select(s => (Access, s)), l, cancellationToken);
        TempData[kept.Changed == 0 ? "StatusMessage" : "ErrorMessage"] = RedactionReviewActions.KeptAllMessage(l, kept);
        return Redirect(Request.Path.ToString());
    }

    /// <summary>Finish review (ADR 0043): what is blurred is drawn into the guide's screenshots for good, by a job.</summary>
    public async Task<IActionResult> OnPostFinishAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetGuideAccess();
        var guide = Access.Guide;
        var count = await reviews.FinishReviewAsync(guide.Id, guide.Title, guide.WorkspaceId, Access.UserId, cancellationToken);
        TempData["StatusMessage"] = count == 0
            ? l["Nothing in this guide's screenshots was waiting to be drawn in."].Value
            : l["The review is finished: what was blurred becomes part of the screenshots in a moment."].Value;
        return Redirect(Request.Path.ToString());
    }
}
