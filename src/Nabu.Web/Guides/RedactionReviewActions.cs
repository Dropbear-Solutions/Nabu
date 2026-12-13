using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Privacy;

namespace Nabu.Web.Guides;

/// <summary>ADR 0075 (Review all): the screenshots a review page lists, and what the page may offer with them.</summary>
/// <param name="Steps">The screenshots, from <see cref="RedactionReviewService.AwaitingReviewAsync"/>.</param>
/// <param name="More">There are more than the page lists; deciding on these brings the next ones.</param>
/// <param name="ShowGuides">The list spans the workspace, so each screenshot names its guide.</param>
/// <param name="CanSeeOriginals">The reader is an Owner or Admin, who may open the screenshot without blurs (audited, ADR 0043).</param>
public sealed record RedactionReviewList(IReadOnlyList<AwaitingReview> Steps, bool More, bool ShowGuides, bool CanSeeOriginals)
{
    public int Pending => Steps.Sum(s => s.Pending);
}

/// <summary>ADR 0075 (Review all): one decision on one screenshot, as the review page's forms send it.</summary>
public sealed class RedactionDecisionInput
{
    public Guid GuideId { get; set; }

    public Guid StepId { get; set; }

    /// <summary>The step's row version when the page was shown, so a decision never applies to a screenshot that changed since.</summary>
    public string? RowVersion { get; set; }

    /// <summary>A detected region to keep blurred.</summary>
    public Guid? Keep { get; set; }

    /// <summary>A detected region to remove: it is not personal data.</summary>
    public Guid? Remove { get; set; }

    /// <summary>Keep every region of the screenshot that waits for review.</summary>
    public bool KeepAll { get; set; }

    /// <summary>The screenshot listed after this one, to go to once this one has nothing left to review.</summary>
    public Guid? Next { get; set; }
}

/// <summary>What a decision did, as a sentence to show.</summary>
/// <param name="Saved">The decision was saved.</param>
/// <param name="StillPending">The screenshot still has regions waiting for review, so the page stays on it.</param>
public sealed record RedactionDecisionOutcome(bool Saved, string Message, bool StillPending);

/// <summary>
/// ADR 0075 (Review all): applies a reviewer's decisions through the step service, exactly as the image editor's Keep
/// and Remove do (<see cref="RedactionReviewService.Decide"/>, then <see cref="StepService.UpdateAsync"/>): the same
/// checks, the same events, a new version of the guide, the images rendered again and the review clock started.
/// </summary>
internal static class RedactionReviewActions
{
    public static async Task<RedactionDecisionOutcome> DecideAsync(
        NabuDbContext db,
        StepService steps,
        GuideAccess access,
        RedactionDecisionInput input,
        IStringLocalizer l,
        CancellationToken cancellationToken)
    {
        var changed = new RedactionDecisionOutcome(false, l["Someone changed that screenshot meanwhile. Here it is as it is now: decide again."], StillPending: true);
        byte[] rowVersion;
        try
        {
            rowVersion = Convert.FromBase64String(input.RowVersion ?? string.Empty);
        }
        catch (FormatException)
        {
            return changed;
        }

        var step = await db.Steps.AsNoTracking()
            .Where(s => s.Id == input.StepId && s.GuideId == access.Guide.Id)
            .Select(s => new { s.ViewJson, s.RowVersion })
            .SingleOrDefaultAsync(cancellationToken);
        if (step is null)
        {
            return new RedactionDecisionOutcome(false, l["That step was deleted meanwhile."], StillPending: false);
        }

        if (!step.RowVersion.AsSpan().SequenceEqual(rowVersion))
        {
            return changed;
        }

        var view = StepView.Parse(step.ViewJson);
        HashSet<Guid> keep = input.KeepAll ? [.. view.Redactions.Where(r => !r.Kept).Select(r => r.Id)] : input.Keep is { } one ? [one] : [];
        HashSet<Guid> remove = input.Remove is { } gone ? [gone] : [];
        if (!view.Redactions.Any(r => keep.Contains(r.Id) || remove.Contains(r.Id)))
        {
            return changed;
        }

        var decided = RedactionReviewService.Decide(view, keep, remove);
        var result = await steps.UpdateAsync(access, input.StepId, new StepChanges(View: decided), rowVersion, cancellationToken);
        return result.Outcome switch
        {
            StepOutcome.Saved => new RedactionDecisionOutcome(
                true,
                input.KeepAll ? l["Every area in that screenshot stays blurred."]
                    : remove.Count > 0 ? l["That area is no longer blurred."]
                    : l["That area stays blurred."],
                decided.PendingRedactions > 0),
            StepOutcome.NotFound => new RedactionDecisionOutcome(false, l["That step was deleted meanwhile."], StillPending: false),
            StepOutcome.Conflict => changed,
            _ => new RedactionDecisionOutcome(false, result.Error ?? l["That change could not be saved."], StillPending: true),
        };
    }

    /// <summary>Keeps every region waiting for review in the listed screenshots; one that changed meanwhile is left as it is.</summary>
    public static async Task<(int Areas, int Screenshots, int Changed)> KeepAllAsync(
        NabuDbContext db,
        StepService steps,
        IEnumerable<(GuideAccess Access, AwaitingReview Step)> listed,
        IStringLocalizer l,
        CancellationToken cancellationToken)
    {
        var (areas, screenshots, changed) = (0, 0, 0);
        foreach (var (access, step) in listed)
        {
            var input = new RedactionDecisionInput { GuideId = step.GuideId, StepId = step.StepId, RowVersion = Convert.ToBase64String(step.RowVersion), KeepAll = true };
            var outcome = await DecideAsync(db, steps, access, input, l, cancellationToken);
            if (outcome.Saved)
            {
                areas += step.Pending;
                screenshots++;
            }
            else
            {
                changed++;
            }
        }

        return (areas, screenshots, changed);
    }

    /// <summary>The message after Keep all.</summary>
    public static string KeptAllMessage(IStringLocalizer l, (int Areas, int Screenshots, int Changed) kept)
    {
        var parts = new List<string>();
        if (kept.Screenshots > 0)
        {
            parts.Add(kept.Areas == 1 ? l["1 area stays blurred."]
                : kept.Screenshots == 1 ? l["{0} areas in 1 screenshot stay blurred.", kept.Areas]
                : l["{0} areas in {1} screenshots stay blurred.", kept.Areas, kept.Screenshots]);
        }

        if (kept.Changed > 0)
        {
            parts.Add(kept.Changed == 1 ? l["1 screenshot changed meanwhile and was left as it is: look at it again."]
                : l["{0} screenshots changed meanwhile and were left as they are: look at them again.", kept.Changed]);
        }

        return parts.Count == 0 ? l["Nothing waits for review."] : string.Join(' ', parts);
    }

    /// <summary>Where the page goes after a decision: the same screenshot while it still waits, otherwise the next one.</summary>
    public static string Fragment(RedactionDecisionInput input, RedactionDecisionOutcome outcome) =>
        outcome.StillPending ? $"#review-{input.StepId}" : input.Next is { } next ? $"#review-{next}" : "#review-list";
}
