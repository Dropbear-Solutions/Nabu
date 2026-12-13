using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// COL-04 (ADR 0058): how many approvals a change to a guide needs before its readers get it: the most that any folder
/// from the top level down to the guide's folder requires, so a folder below cannot ask for fewer. 0 means none.
/// </summary>
public sealed class ApprovalPolicy(NabuDbContext db)
{
    /// <summary>The most approvals a folder can require.</summary>
    public const int MaxRequired = 10;

    public async Task<int> RequiredForFolderAsync(Guid folderId, CancellationToken cancellationToken)
    {
        var path = await db.Folders.AsNoTracking().Where(f => f.Id == folderId).Select(f => f.Path).SingleOrDefaultAsync(cancellationToken);
        return path is null ? 0 : await RequiredForPathAsync(path, cancellationToken);
    }

    /// <summary>What the folders on <paramref name="path"/> require.</summary>
    public async Task<int> RequiredForPathAsync(string path, CancellationToken cancellationToken)
    {
        var ids = FolderIdsOf(path);
        return await db.Folders.AsNoTracking().Where(f => ids.Contains(f.Id)).MaxAsync(f => (int?)f.RequiredApprovals, cancellationToken) ?? 0;
    }

    /// <summary>For the library: what each folder requires.</summary>
    public async Task<IReadOnlyDictionary<Guid, int>> RequiredForFoldersAsync(IReadOnlyCollection<Guid> folderIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folderIds);
        if (folderIds.Count == 0)
        {
            return new Dictionary<Guid, int>();
        }

        var ids = folderIds.Distinct().ToList();
        var paths = await db.Folders.AsNoTracking().Where(f => ids.Contains(f.Id)).Select(f => new { f.Id, f.Path }).ToListAsync(cancellationToken);
        var all = paths.SelectMany(p => FolderIdsOf(p.Path)).Distinct().ToList();
        var requiring = await db.Folders.AsNoTracking()
            .Where(f => all.Contains(f.Id) && f.RequiredApprovals > 0)
            .ToDictionaryAsync(f => f.Id, f => f.RequiredApprovals, cancellationToken);
        return paths.ToDictionary(p => p.Id, p => FolderIdsOf(p.Path).Select(id => requiring.GetValueOrDefault(id)).DefaultIfEmpty(0).Max());
    }

    /// <summary>The folders on a path, from the top level down (ADR 0026).</summary>
    public static IReadOnlyList<Guid> FolderIdsOf(string path) =>
        [.. (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment => Guid.TryParseExact(segment, "N", out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)];
}

/// <summary>A guide as one person reads it: the guide itself, or the version published for its readers (COL-04).</summary>
public sealed record ReadableGuide(
    string Title,
    string DescriptionHtml,
    string DescriptionText,
    DateTime UpdatedUtc,
    IReadOnlyList<Step> Rows,
    int? PublishedNumber);

/// <summary>
/// COL-04 (ADR 0058): what a person reads of a guide. People who can edit it read the guide itself (the draft); in a
/// folder that requires approvals, everyone else (its readers, share links, the exports they make) reads the version
/// approved last, and nothing at all while none has been. Elsewhere everyone reads the guide itself, as before.
/// </summary>
public sealed class GuideReaders(NabuDbContext db, ApprovalPolicy policy)
{
    /// <summary>Whether people who cannot edit the guide read a published version of it.</summary>
    public async Task<bool> PinnedAsync(Guide guide, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        return await policy.RequiredForFolderAsync(guide.FolderId, cancellationToken) > 0;
    }

    /// <summary>The guide as the person reads it; null when they get nothing (it waits for its first approval).</summary>
    public async Task<ReadableGuide?> ReadAsync(Guide guide, bool seesDraft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        if (seesDraft || !await PinnedAsync(guide, cancellationToken))
        {
            var steps = await db.Steps.AsNoTracking()
                .Where(s => s.GuideId == guide.Id)
                .OrderBy(s => s.SortOrder)
                .ThenBy(s => s.CreatedUtc)
                .ToListAsync(cancellationToken);
            return new ReadableGuide(guide.Title, guide.DescriptionHtml, guide.DescriptionText, guide.UpdatedUtc, steps, null);
        }

        return await PublishedAsync(guide, cancellationToken);
    }

    /// <summary>The version published for the guide's readers, as rows nobody saves; null when there is none.</summary>
    public async Task<ReadableGuide?> PublishedAsync(Guide guide, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        if (guide.PublishedVersionNumber is not { } number)
        {
            return null;
        }

        var version = await db.GuideVersions.AsNoTracking()
            .Where(v => v.GuideId == guide.Id && v.Number == number)
            .Select(v => new { v.Snapshot, v.CreatedUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (version is null)
        {
            return null;
        }

        var snapshot = GuideSnapshots.Read(version.Snapshot);
        var at = guide.PublishedUtc ?? version.CreatedUtc;
        return new ReadableGuide(
            snapshot.Title,
            snapshot.DescriptionHtml,
            snapshot.DescriptionText,
            at,
            [.. snapshot.Rows.Select((row, i) => VersionService.StepOf(guide.Id, row, i, at))],
            number);
    }

    /// <summary>One row as the person reads it; null when they cannot (not in what they read).</summary>
    public async Task<Step?> StepAsync(Guide guide, Guid stepId, bool seesDraft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        if (seesDraft || !await PinnedAsync(guide, cancellationToken))
        {
            return await db.Steps.AsNoTracking().SingleOrDefaultAsync(s => s.Id == stepId && s.GuideId == guide.Id, cancellationToken);
        }

        return (await PublishedAsync(guide, cancellationToken))?.Rows.FirstOrDefault(r => r.Id == stepId);
    }

    /// <summary>
    /// PAG-03 (ADR 0074): version <paramref name="number"/> of the guide, as a page that pins it shows it to this person;
    /// null when they may not read it or it does not exist. People who can edit the guide read any of its versions; in
    /// a folder that requires approvals, everyone else reads only a version that was published to readers.
    /// </summary>
    public async Task<ReadableGuide?> VersionAsync(Guide guide, int number, bool seesDraft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        if (!seesDraft && await PinnedAsync(guide, cancellationToken) && !await WasPublishedAsync(guide, number, cancellationToken))
        {
            return null;
        }

        var version = await db.GuideVersions.AsNoTracking()
            .Where(v => v.GuideId == guide.Id && v.Number == number)
            .Select(v => new { v.Snapshot, v.CreatedUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (version is null)
        {
            return null;
        }

        var snapshot = GuideSnapshots.Read(version.Snapshot);
        return new ReadableGuide(
            snapshot.Title,
            snapshot.DescriptionHtml,
            snapshot.DescriptionText,
            version.CreatedUtc,
            [.. snapshot.Rows.Select((row, i) => VersionService.StepOf(guide.Id, row, i, version.CreatedUtc))],
            number);
    }

    /// <summary>
    /// PAG-03 and COL-04: whether version <paramref name="number"/> was ever what the guide's readers got: the version
    /// published now, one made when its folder started to require approvals, or one a review approved.
    /// </summary>
    public async Task<bool> WasPublishedAsync(Guide guide, int number, CancellationToken cancellationToken) =>
        (await PublishedNumbersAsync(guide, cancellationToken)).Contains(number);

    /// <summary>PAG-03: the numbers of every version that was published to the guide's readers (<see cref="WasPublishedAsync"/>).</summary>
    public async Task<IReadOnlySet<int>> PublishedNumbersAsync(Guide guide, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        var numbers = new HashSet<int>(await db.GuideVersions.AsNoTracking()
            .Where(v => v.GuideId == guide.Id && v.Kind == GuideVersionKind.Published)
            .Select(v => v.Number)
            .Union(db.GuideReviews.AsNoTracking().Where(r => r.ItemId == guide.Id && r.State == GuideReviewState.Approved).Select(r => r.VersionNumber))
            .ToListAsync(cancellationToken));
        if (guide.PublishedVersionNumber is { } current)
        {
            numbers.Add(current);
        }

        return numbers;
    }
}

/// <summary>A reviewer of a review, with their decision.</summary>
public sealed record ReviewerView(Guid UserId, string Name, ReviewDecision? Decision, DateTime? DecidedUtc, string? Comment);

/// <summary>A review as the editor shows it.</summary>
public sealed record ReviewView(
    Guid Id,
    int VersionNumber,
    GuideReviewState State,
    Guid? RequestedById,
    string? RequestedByName,
    DateTime RequestedUtc,
    int RequiredApprovals,
    string? Message,
    DateTime? ClosedUtc,
    IReadOnlyList<ReviewerView> Reviewers)
{
    public int Approvals => Reviewers.Count(r => r.Decision == ReviewDecision.Approved);
}

/// <summary>
/// COL-04: where a guide stands: what its folders require, the version its readers get and since when, the open review
/// and the last one closed.
/// </summary>
public sealed record ApprovalState(int RequiredApprovals, int? PublishedNumber, DateTime? PublishedUtc, ReviewView? Open, ReviewView? LastClosed);

/// <summary>
/// What a review command did; <see cref="Status"/> and <see cref="GuideRowVersion"/> when the guide's row changed, and
/// <see cref="Field"/> the request field an <see cref="StepOutcome.Invalid"/> error is about, when it is about one.
/// </summary>
public sealed record ReviewResult(StepOutcome Outcome, string? Error = null, Guid? ReviewId = null, bool Published = false, GuideStatus? Status = null, byte[]? GuideRowVersion = null, string? Field = null);

/// <summary>A person who could review a guide.</summary>
public sealed record ReviewerCandidate(Guid Id, string Name, string? Email);

/// <summary>
/// COL-04 (ADR 0058): reviews. Someone who edits a guide sends the guide as it is, with what is blurred drawn in, to
/// people who can edit it too; each approves or asks for changes. The approval that brings the count to what the folder
/// requires publishes that version for the guide's readers, whatever happened to the guide since; one request for
/// changes closes the review. A newer request replaces the open one. ADR 0074: pages are reviewed by the same code, in
/// tables of their own (<see cref="ItemReview"/>); what differs (the version kept, the item's row, its events and
/// texts) is a <see cref="Subject{TReview, TReviewer}"/>.
/// </summary>
public sealed class ReviewService(
    NabuDbContext db,
    ApprovalPolicy policy,
    VersionService versions,
    Pages.PageVersionService pageVersions,
    GuideMediaService media,
    ContentStore content,
    IPermissionService permissions,
    IDomainEvents events,
    Privacy.RedactionReviewService redactions,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<ReviewService> logger)
{
    public const int MaxCandidates = 50;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public Task<ApprovalState> StateAsync(IItemAccess access, CancellationToken cancellationToken) => access switch
    {
        Pages.PageAccess page => StateAsync(Of(page), cancellationToken),
        GuideAccess guide => StateAsync(Of(guide), cancellationToken),
        _ => throw new ArgumentException("Guides and pages are reviewed.", nameof(access)),
    };

    /// <summary>People who could review the item: members who can edit it, except the person asking.</summary>
    public async Task<IReadOnlyList<ReviewerCandidate>> CandidatesAsync(IItemAccess access, string? query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var text = (query ?? string.Empty).Trim();
        text = text.Length > 100 ? text[..100] : text;
        var people = from m in db.WorkspaceMembers.AsNoTracking()
                     join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                     where m.WorkspaceId == access.WorkspaceId
                         && m.Role >= WorkspaceRole.Viewer
                         && m.UserId != access.UserId
                         && u.DeactivatedUtc == null
                         && !u.IsServiceAccount
                     select new { u.Id, u.DisplayName, u.Email };
        if (text.Length > 0)
        {
            // EF Core escapes LIKE wildcards in the parameter, so the text is matched literally.
            people = people.Where(p => p.DisplayName.Contains(text) || (p.Email != null && p.Email.Contains(text)));
        }

        var found = await people.OrderBy(p => p.DisplayName).ThenBy(p => p.Email).Take(MaxCandidates * 2).ToListAsync(cancellationToken);
        var result = new List<ReviewerCandidate>();
        foreach (var person in found)
        {
            if (await permissions.GetLevelAsync(person.Id, access.Item, cancellationToken) >= AccessLevel.Edit)
            {
                result.Add(new ReviewerCandidate(person.Id, person.DisplayName, person.Email));
            }

            if (result.Count == MaxCandidates)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>
    /// Sends the item as it is to <paramref name="reviewerIds"/>. They must be able to edit it, the person asking is
    /// not one of them, and there must be at least as many as the folder requires approvals.
    /// </summary>
    public Task<ReviewResult> RequestAsync(IItemAccess access, IReadOnlyCollection<Guid> reviewerIds, string? message, CancellationToken cancellationToken) => access switch
    {
        Pages.PageAccess page => RequestAsync(Of(page), reviewerIds, message, cancellationToken),
        GuideAccess guide => RequestAsync(Of(guide), reviewerIds, message, cancellationToken),
        _ => throw new ArgumentException("Guides and pages are reviewed.", nameof(access)),
    };

    /// <summary>
    /// A reviewer approves the version under review or asks for changes (and can change their mind while it is open).
    /// The approval that brings the count to what the review needs publishes the version; asking for changes closes it,
    /// and needs a comment saying what should change (COL-04). A comment with an approval is optional.
    /// </summary>
    public Task<ReviewResult> DecideAsync(IItemAccess access, Guid reviewId, ReviewDecision decision, string? comment, CancellationToken cancellationToken) => access switch
    {
        Pages.PageAccess page => DecideAsync(Of(page), reviewId, decision, comment, cancellationToken),
        GuideAccess guide => DecideAsync(Of(guide), reviewId, decision, comment, cancellationToken),
        _ => throw new ArgumentException("Guides and pages are reviewed.", nameof(access)),
    };

    /// <summary>Someone who edits the item takes its open review back.</summary>
    public Task<ReviewResult> WithdrawAsync(IItemAccess access, Guid reviewId, CancellationToken cancellationToken) => access switch
    {
        Pages.PageAccess page => WithdrawAsync(Of(page), reviewId, cancellationToken),
        GuideAccess guide => WithdrawAsync(Of(guide), reviewId, cancellationToken),
        _ => throw new ArgumentException("Guides and pages are reviewed.", nameof(access)),
    };

    /// <summary>
    /// COL-04: when a folder starts to require approvals, a guide its readers could see stays as they saw it: its
    /// current state, with what is blurred drawn in, becomes its published version. Nothing when it has one already.
    /// </summary>
    public async Task<GuideVersion?> PublishCurrentAsync(Guid guideId, CancellationToken cancellationToken)
    {
        var guide = await db.Guides.AsNoTracking().Where(g => g.Id == guideId && g.DeletedUtc == null).Select(g => new { g.PublishedVersionNumber }).SingleOrDefaultAsync(cancellationToken);
        if (guide is not { PublishedVersionNumber: null })
        {
            return null;
        }

        var snapshot = await BakedSnapshotAsync(guideId, cancellationToken);
        if (snapshot is null)
        {
            return null;
        }

        var version = await versions.CreateAsync(guideId, GuideVersionKind.Published, null, null, null, snapshot, cancellationToken);
        if (version is null)
        {
            return null;
        }

        var now = Now;
        await db.Guides.Where(g => g.Id == guideId && g.PublishedVersionNumber == null)
            .ExecuteUpdateAsync(set => set.SetProperty(g => g.PublishedVersionNumber, version.Number).SetProperty(g => g.PublishedUtc, now), cancellationToken);

        // ADR 0058 (amended 2026-12-10): its readers search its published words.
        await PublishedSearchTexts.WriteGuideAsync(db, guideId, version.Number, PublishedSearchTexts.Of(snapshot), cancellationToken);
        return version;
    }

    private async Task<ApprovalState> StateAsync<TReview, TReviewer>(Subject<TReview, TReviewer> subject, CancellationToken cancellationToken)
        where TReview : ItemReview, new()
        where TReviewer : ItemReviewer, new()
    {
        var required = await policy.RequiredForFolderAsync(subject.Access.FolderId, cancellationToken);
        var id = subject.Access.Item.Id;
        var reviews = await subject.Reviews.AsNoTracking()
            .Where(r => r.ItemId == id)
            .OrderByDescending(r => r.RequestedUtc)
            .Take(2)
            .ToListAsync(cancellationToken);
        var open = reviews.FirstOrDefault(r => r.State == GuideReviewState.Open);
        var closed = reviews.FirstOrDefault(r => r.State != GuideReviewState.Open);
        return new ApprovalState(
            required,
            subject.PublishedNumber,
            subject.PublishedUtc,
            open is null ? null : await ViewAsync(subject, open, cancellationToken),
            closed is null ? null : await ViewAsync(subject, closed, cancellationToken));
    }

    private async Task<ReviewView> ViewAsync<TReview, TReviewer>(Subject<TReview, TReviewer> subject, TReview review, CancellationToken cancellationToken)
        where TReview : ItemReview, new()
        where TReviewer : ItemReviewer, new()
    {
        var reviewers = await (from r in subject.Reviewers.AsNoTracking()
                               join u in db.Users.AsNoTracking() on r.UserId equals u.Id
                               where r.ReviewId == review.Id
                               orderby u.DisplayName
                               select new ReviewerView(r.UserId, u.DisplayName, r.Decision, r.DecidedUtc, r.Comment))
            .ToListAsync(cancellationToken);
        var requester = review.RequestedById is { } id
            ? await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.DisplayName).SingleOrDefaultAsync(cancellationToken)
            : null;
        return new ReviewView(review.Id, review.VersionNumber, review.State, review.RequestedById, requester, review.RequestedUtc, review.RequiredApprovals, review.Message, review.ClosedUtc, reviewers);
    }

    private async Task<ReviewResult> RequestAsync<TReview, TReviewer>(Subject<TReview, TReviewer> subject, IReadOnlyCollection<Guid> reviewerIds, string? message, CancellationToken cancellationToken)
        where TReview : ItemReview, new()
        where TReviewer : ItemReviewer, new()
    {
        ArgumentNullException.ThrowIfNull(reviewerIds);
        var access = subject.Access;
        var texts = subject.Texts;
        if (!access.CanEdit)
        {
            return Invalid(texts.CannotEdit);
        }

        var item = access.Item;
        var required = await policy.RequiredForFolderAsync(access.FolderId, cancellationToken);
        if (required == 0)
        {
            return Invalid(texts.NotRequired);
        }

        var reviewers = reviewerIds.Distinct().ToList();
        if (reviewers.Contains(access.UserId))
        {
            return Invalid(l["You cannot review your own request."]);
        }

        if (reviewers.Count < required)
        {
            return Invalid(required == 1 ? l["Choose a reviewer."] : l["Choose at least {0} reviewers.", required]);
        }

        if (reviewers.Count > ItemReview.MaxReviewers)
        {
            return Invalid(l["Choose at most {0} reviewers.", ItemReview.MaxReviewers]);
        }

        var people = await db.Users.AsNoTracking()
            .Where(u => reviewers.Contains(u.Id) && u.DeactivatedUtc == null && !u.IsServiceAccount)
            .Select(u => new { u.Id, u.DisplayName })
            .ToListAsync(cancellationToken);
        foreach (var id in reviewers)
        {
            var person = people.FirstOrDefault(p => p.Id == id);
            if (person is null || await permissions.GetLevelAsync(id, item, cancellationToken) < AccessLevel.Edit)
            {
                return Invalid(person is null ? texts.ChooseEditors : texts.CannotReview(person.DisplayName));
            }
        }

        var note = Clean(message);
        if (note?.Length > ItemReview.MessageMaxLength)
        {
            return Invalid(l["The message is too long."]);
        }

        // The version the reviewers see and approve, whatever happens to the item meanwhile.
        if (await subject.KeepVersionAsync(access.UserId, cancellationToken) is not { } number)
        {
            return Invalid(texts.Empty);
        }

        var review = new TReview
        {
            ItemId = item.Id,
            VersionNumber = number,
            RequestedById = access.UserId,
            RequestedUtc = Now,
            RequiredApprovals = required,
            Message = note,
            State = GuideReviewState.Open,
        };
        try
        {
            var rowVersion = await InTransactionAsync(async ct =>
            {
                // A newer request replaces the open one: its approvals were for another version.
                await subject.Reviews.Where(r => r.ItemId == item.Id && r.State == GuideReviewState.Open)
                    .ExecuteUpdateAsync(
                        set => set.SetProperty(r => r.State, GuideReviewState.Superseded)
                            .SetProperty(r => r.ClosedUtc, review.RequestedUtc)
                            .SetProperty(r => r.ClosedById, access.UserId),
                        ct);
                subject.Reviews.Add(review);
                subject.Reviewers.AddRange(reviewers.Select(id => new TReviewer { ReviewId = review.Id, UserId = id }));
                subject.Requested(review, reviewers);
                return await subject.SetStatusAsync(GuideStatus.InReview, null, ct);
            }, cancellationToken);
            logger.LogInformation("Version {Number} of {ItemType} {ItemId} sent for review to {Count} people by {UserId}.", number, item.Type, item.Id, reviewers.Count, access.UserId);
            return new ReviewResult(StepOutcome.Saved, ReviewId: review.Id, Status: GuideStatus.InReview, GuideRowVersion: rowVersion);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.ChangeTracker.Clear();
            return new ReviewResult(StepOutcome.Conflict, texts.SameMoment);
        }
    }

    private async Task<ReviewResult> DecideAsync<TReview, TReviewer>(Subject<TReview, TReviewer> subject, Guid reviewId, ReviewDecision decision, string? comment, CancellationToken cancellationToken)
        where TReview : ItemReview, new()
        where TReviewer : ItemReviewer, new()
    {
        var access = subject.Access;
        if (!access.CanEdit)
        {
            return Invalid(subject.Texts.CannotEdit);
        }

        var note = Clean(comment);
        if (note?.Length > ItemReviewer.CommentMaxLength)
        {
            return Invalid(l["The comment is too long."], CommentField);
        }

        // COL-04: reviewers "approve, or reject with a comment". Whoever sent the item needs to know what to change.
        if (decision == ReviewDecision.ChangesRequested && note is null)
        {
            return Invalid(l["Say what should change before you ask for changes."], CommentField);
        }

        var now = Now;
        return await InTransactionAsync(async ct =>
        {
            var review = await subject.Lock(reviewId).SingleOrDefaultAsync(ct);
            if (review is null)
            {
                return new ReviewResult(StepOutcome.NotFound);
            }

            if (review.State != GuideReviewState.Open)
            {
                return new ReviewResult(StepOutcome.Conflict, l["This review is closed."]);
            }

            var reviewer = await subject.Reviewers.SingleOrDefaultAsync(r => r.ReviewId == reviewId && r.UserId == access.UserId, ct);
            if (reviewer is null)
            {
                return Invalid(l["You were not asked to review this version."]);
            }

            reviewer.Decision = decision;
            reviewer.DecidedUtc = now;
            reviewer.Comment = note;
            var published = false;
            GuideStatus? status = null;
            if (decision == ReviewDecision.ChangesRequested)
            {
                Close(review, GuideReviewState.ChangesRequested, access.UserId, now);
                status = subject.PublishedNumber is null ? GuideStatus.Draft : GuideStatus.Published;
            }
            else
            {
                var others = await subject.Reviewers.CountAsync(r => r.ReviewId == reviewId && r.UserId != access.UserId && r.Decision == ReviewDecision.Approved, ct);
                if (others + 1 >= review.RequiredApprovals)
                {
                    Close(review, GuideReviewState.Approved, access.UserId, now);
                    published = true;
                    status = GuideStatus.Published;
                }
            }

            byte[]? rowVersion = null;
            if (status is { } newStatus)
            {
                rowVersion = await subject.SetStatusAsync(newStatus, published ? review.VersionNumber : null, ct);
            }

            subject.Decided(review, decision, published);
            if (published)
            {
                subject.Published(review);
                logger.LogInformation("Version {Number} of {ItemType} {ItemId} published by the approval of {UserId}.", review.VersionNumber, access.Item.Type, access.Item.Id, access.UserId);
            }

            return new ReviewResult(StepOutcome.Saved, ReviewId: review.Id, Published: published, Status: status, GuideRowVersion: rowVersion);
        }, cancellationToken);
    }

    private async Task<ReviewResult> WithdrawAsync<TReview, TReviewer>(Subject<TReview, TReviewer> subject, Guid reviewId, CancellationToken cancellationToken)
        where TReview : ItemReview, new()
        where TReviewer : ItemReviewer, new()
    {
        var access = subject.Access;
        if (!access.CanEdit)
        {
            return Invalid(subject.Texts.CannotEdit);
        }

        var now = Now;
        return await InTransactionAsync(async ct =>
        {
            var review = await subject.Lock(reviewId).SingleOrDefaultAsync(ct);
            if (review is null)
            {
                return new ReviewResult(StepOutcome.NotFound);
            }

            if (review.State != GuideReviewState.Open)
            {
                return new ReviewResult(StepOutcome.Conflict, l["This review is closed."]);
            }

            Close(review, GuideReviewState.Withdrawn, access.UserId, now);
            var status = subject.PublishedNumber is null ? GuideStatus.Draft : GuideStatus.Published;
            var rowVersion = await subject.SetStatusAsync(status, null, ct);
            subject.Withdrawn(review);
            return new ReviewResult(StepOutcome.Saved, ReviewId: review.Id, Status: status, GuideRowVersion: rowVersion);
        }, cancellationToken);
    }

    /// <summary>A guide under review: its tables, the version a review keeps (blurs drawn in), its row and its events.</summary>
    private Subject<GuideReview, GuideReviewer> Of(GuideAccess access)
    {
        var guide = access.Guide;
        return new Subject<GuideReview, GuideReviewer>(
            access,
            db.GuideReviews,
            db.GuideReviewers,
            reviewId => db.GuideReviews.FromSql($"SELECT * FROM [GuideReviews] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {reviewId} AND [GuideId] = {guide.Id}"),
            () => guide.PublishedVersionNumber,
            () => guide.PublishedUtc,
            async (userId, ct) =>
            {
                var snapshot = await BakedSnapshotAsync(guide.Id, ct);
                return snapshot is null || snapshot.Rows.Count == 0
                    ? null
                    : (await versions.CreateAsync(guide.Id, GuideVersionKind.Review, null, userId, null, snapshot, ct))?.Number;
            },
            (status, published, ct) => SetGuideStatusAsync(access, status, published, ct),
            (review, reviewers) => events.Raise(new GuideReviewRequested(guide.Id, guide.Title, review.Id, review.VersionNumber, reviewers) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId }),
            (review, decision, published) => events.Raise(new GuideReviewDecided(guide.Id, guide.Title, review.Id, review.VersionNumber, decision.ToString(), published, review.RequestedById)
            {
                WorkspaceId = guide.WorkspaceId,
                ActorUserId = access.UserId,
            }),
            review =>
            {
                events.Raise(new GuidePublished(guide.Id, guide.Title) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId });

                // PRV-07 (ADR 0043): publishing ends the redaction review of the guide's screenshots, as it does
                // without approvals. The published version has what was blurred drawn in already.
                redactions.EndReviewOnPublish(guide.Id);
            },
            review => events.Raise(new GuideReviewWithdrawn(guide.Id, guide.Title, review.Id, review.VersionNumber) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId }),
            new ReviewTexts(
                l["You cannot edit this guide."],
                l["This guide's folder does not require approvals: set its status to Published instead."],
                l["Add a step before sending the guide for review."],
                l["Choose reviewers from the people who can edit this guide."],
                name => l["{0} cannot edit this guide, so cannot review it.", name],
                l["Someone else sent this guide for review at the same moment."]));
    }

    /// <summary>ADR 0074: a page under review: its tables, the version a review keeps, its row and its events.</summary>
    private Subject<Core.Pages.PageReview, Core.Pages.PageReviewer> Of(Pages.PageAccess access)
    {
        var page = access.Page;
        return new Subject<Core.Pages.PageReview, Core.Pages.PageReviewer>(
            access,
            db.PageReviews,
            db.PageReviewers,
            reviewId => db.PageReviews.FromSql($"SELECT * FROM [PageReviews] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {reviewId} AND [PageId] = {page.Id}"),
            () => page.PublishedVersionNumber,
            () => page.PublishedUtc,
            async (userId, ct) => await db.PageBlocks.AnyAsync(b => b.PageId == page.Id, ct)
                ? (await pageVersions.CreateAsync(page.Id, GuideVersionKind.Review, null, userId, ct))?.Number
                : null,
            (status, published, ct) => SetPageStatusAsync(access, status, published, ct),
            (review, reviewers) => events.Raise(new PageReviewRequested(page.Id, page.Title, review.Id, review.VersionNumber, reviewers) { WorkspaceId = page.WorkspaceId, ActorUserId = access.UserId }),
            (review, decision, published) => events.Raise(new PageReviewDecided(page.Id, page.Title, review.Id, review.VersionNumber, decision.ToString(), published, review.RequestedById)
            {
                WorkspaceId = page.WorkspaceId,
                ActorUserId = access.UserId,
            }),
            review => events.Raise(new PagePublished(page.Id, page.Title, review.VersionNumber) { WorkspaceId = page.WorkspaceId, ActorUserId = access.UserId }),
            review => events.Raise(new PageReviewWithdrawn(page.Id, page.Title, review.Id, review.VersionNumber) { WorkspaceId = page.WorkspaceId, ActorUserId = access.UserId }),
            new ReviewTexts(
                l["You cannot edit this page."],
                l["This page's folder does not require approvals: set its status to Published instead."],
                l["Add a block before sending the page for review."],
                l["Choose reviewers from the people who can edit this page."],
                name => l["{0} cannot edit this page, so cannot review it.", name],
                l["Someone else sent this page for review at the same moment."]));
    }

    /// <summary>
    /// EDT-12 (ADR 0057): publishing a guide in a folder without approvals keeps a version of it as it is published,
    /// with what is blurred drawn in, as an approval does, so its history shows what was published and when. Its
    /// readers still read the guide as it is: only a folder that requires approvals pins a version for them (ADR 0058).
    /// </summary>
    public async Task<GuideVersion?> KeepPublishedAsync(Guid guideId, Guid? publisherId, CancellationToken cancellationToken)
    {
        var snapshot = await BakedSnapshotAsync(guideId, cancellationToken);
        return snapshot is null
            ? null
            : await versions.CreateAsync(guideId, GuideVersionKind.Published, null, publisherId, null, snapshot, cancellationToken);
    }

    /// <summary>
    /// The guide as it is, with what is blurred drawn into its screenshots as files of their own (PRV-07), so what is
    /// approved and published never depends on a review of blurs still going on, nor on originals kept for Admins.
    /// </summary>
    private async Task<GuideSnapshot?> BakedSnapshotAsync(Guid guideId, CancellationToken cancellationToken)
    {
        var snapshot = await versions.SnapshotAsync(guideId, cancellationToken);
        if (snapshot is null)
        {
            return null;
        }

        var now = Now;
        var rows = new List<SnapshotRow>(snapshot.Rows.Count);
        foreach (var row in snapshot.Rows)
        {
            if (row.Image is not { } image || !StepView.Parse(image.ViewJson).BlurredRegions.Any())
            {
                rows.Add(row);
                continue;
            }

            var baked = await media.BakeAsync(VersionService.StepOf(guideId, row, 0, now), content, cancellationToken);
            if (baked is null)
            {
                logger.LogWarning("The screenshot of step {StepId} is missing; its version for review has none.", row.Id);
            }

            rows.Add(row with { Image = baked is null ? null : new SnapshotImage(baked.Key, baked.Width, baked.Height, baked.ViewJson, now, null) });
        }

        return snapshot with { Rows = rows };
    }

    private static void Close(ItemReview review, GuideReviewState state, Guid userId, DateTime now)
    {
        review.State = state;
        review.ClosedUtc = now;
        review.ClosedById = userId;
    }

    /// <summary>
    /// The guide's status (and published version) as the review decides them, without the guide's row version check:
    /// these fields belong to the review, not to the editor. Audited as any status change. Returns the new row version.
    /// </summary>
    private async Task<byte[]> SetGuideStatusAsync(GuideAccess access, GuideStatus status, int? published, CancellationToken cancellationToken)
    {
        var guide = access.Guide;
        var previous = await db.Guides.AsNoTracking().Where(g => g.Id == guide.Id).Select(g => g.Status).SingleAsync(cancellationToken);
        var now = Now;
        // OUTPUT ... INTO: Guides has a trigger (NFR-03, ADR 0070), and SQL Server refuses a plain OUTPUT clause there.
        var rowVersion = published is { } number
            ? await db.Database.SqlQuery<byte[]>($"""
                DECLARE @changed TABLE ([Value] binary(8));
                UPDATE [Guides] SET [Status] = {(int)status}, [PublishedVersionNumber] = {number}, [PublishedUtc] = {now} OUTPUT inserted.[RowVersion] INTO @changed WHERE [Id] = {guide.Id};
                SELECT [Value] FROM @changed;
                """).ToListAsync(cancellationToken)
            : await db.Database.SqlQuery<byte[]>($"""
                DECLARE @changed TABLE ([Value] binary(8));
                UPDATE [Guides] SET [Status] = {(int)status} OUTPUT inserted.[RowVersion] INTO @changed WHERE [Id] = {guide.Id};
                SELECT [Value] FROM @changed;
                """).ToListAsync(cancellationToken);
        if (published is { } version)
        {
            // ADR 0058 (amended 2026-12-10): its readers search the words of the version they now read.
            await PublishedSearchTexts.WriteGuideAsync(db, guide.Id, version, cancellationToken);
        }

        if (previous != status)
        {
            events.Raise(new GuideStatusChanged(guide.Id, guide.Title, previous.ToString(), status.ToString()) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId });
        }

        // Keep the guide this request holds (no longer tracked) in step with its row.
        guide.Status = status;
        if (published is { } publishedNumber)
        {
            guide.PublishedVersionNumber = publishedNumber;
            guide.PublishedUtc = now;
        }

        guide.RowVersion = rowVersion.Single();
        return guide.RowVersion;
    }

    /// <summary>ADR 0074: the page's status (and published version) as the review decides them, as for a guide.</summary>
    private async Task<byte[]> SetPageStatusAsync(Pages.PageAccess access, GuideStatus status, int? published, CancellationToken cancellationToken)
    {
        var page = access.Page;
        var previous = await db.Pages.AsNoTracking().Where(p => p.Id == page.Id).Select(p => p.Status).SingleAsync(cancellationToken);
        var now = Now;
        var rowVersion = published is { } number
            ? await db.Database.SqlQuery<byte[]>($"""
                DECLARE @changed TABLE ([Value] binary(8));
                UPDATE [Pages] SET [Status] = {(int)status}, [PublishedVersionNumber] = {number}, [PublishedUtc] = {now} OUTPUT inserted.[RowVersion] INTO @changed WHERE [Id] = {page.Id};
                SELECT [Value] FROM @changed;
                """).ToListAsync(cancellationToken)
            : await db.Database.SqlQuery<byte[]>($"""
                DECLARE @changed TABLE ([Value] binary(8));
                UPDATE [Pages] SET [Status] = {(int)status} OUTPUT inserted.[RowVersion] INTO @changed WHERE [Id] = {page.Id};
                SELECT [Value] FROM @changed;
                """).ToListAsync(cancellationToken);
        if (published is { } version)
        {
            await PublishedSearchTexts.WritePageAsync(db, page.Id, version, cancellationToken);
        }

        if (previous != status)
        {
            events.Raise(new PageStatusChanged(page.Id, page.Title, previous.ToString(), status.ToString()) { WorkspaceId = page.WorkspaceId, ActorUserId = access.UserId });
        }

        page.Status = status;
        if (published is { } publishedNumber)
        {
            page.PublishedVersionNumber = publishedNumber;
            page.PublishedUtc = now;
        }

        page.RowVersion = rowVersion.Single();
        return page.RowVersion;
    }

    /// <summary>Runs <paramref name="work"/> and saves what it staged in one transaction; a retry starts afresh.</summary>
    private Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var result = await work(ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        }, cancellationToken);

    private static string? Clean(string? text)
    {
        var trimmed = text?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static ReviewResult Invalid(string error, string? field = null) => new(StepOutcome.Invalid, error, Field: field);

    /// <summary>The request field a reviewer's comment comes in, named in the problem when it is missing or too long.</summary>
    private const string CommentField = "comment";

    /// <summary>What a review says of the kind of item it is about (ADR 0074).</summary>
    private sealed record ReviewTexts(string CannotEdit, string NotRequired, string Empty, string ChooseEditors, Func<string, string> CannotReview, string SameMoment);

    /// <summary>
    /// What reviews need of the kind of item they are about (ADR 0074): its review tables, the review locked for a
    /// decision, the version its readers get, keeping the version to review (null when there is nothing to review), its
    /// status and published version, and its events.
    /// </summary>
    private sealed record Subject<TReview, TReviewer>(
        IItemAccess Access,
        DbSet<TReview> Reviews,
        DbSet<TReviewer> Reviewers,
        Func<Guid, IQueryable<TReview>> Lock,
        Func<int?> PublishedNumberOf,
        Func<DateTime?> PublishedUtcOf,
        Func<Guid, CancellationToken, Task<int?>> KeepVersionAsync,
        Func<GuideStatus, int?, CancellationToken, Task<byte[]>> SetStatusAsync,
        Action<TReview, IReadOnlyList<Guid>> Requested,
        Action<TReview, ReviewDecision, bool> Decided,
        Action<TReview> Published,
        Action<TReview> Withdrawn,
        ReviewTexts Texts)
        where TReview : ItemReview, new()
        where TReviewer : ItemReviewer, new()
    {
        public int? PublishedNumber => PublishedNumberOf();

        public DateTime? PublishedUtc => PublishedUtcOf();
    }
}

/// <summary>
/// COL-04 (ADR 0058): after a folder started to require approvals, makes a published version of each guide below it
/// that its readers could see (Published or Archived) and that no folder required approvals for before, a batch at a
/// time; ADR 0074: and of each such page.
/// </summary>
public sealed record PublishExistingGuidesJob(Guid FolderId) : IJobPayload
{
    public static string JobType => "guide.publish-existing";

    public const int BatchSize = 20;
}

internal sealed class PublishExistingGuidesJobHandler(NabuDbContext db, ReviewService reviews, Pages.PageVersionService pageVersions, IJobQueue jobs, ILogger<PublishExistingGuidesJobHandler> logger)
    : IJobHandler<PublishExistingGuidesJob>
{
    public async Task HandleAsync(PublishExistingGuidesJob payload, JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var path = await db.Folders.AsNoTracking().Where(f => f.Id == payload.FolderId && f.RequiredApprovals > 0).Select(f => f.Path).SingleOrDefaultAsync(cancellationToken);
        if (path is null)
        {
            return;
        }

        var batch = await (from g in db.Guides.AsNoTracking()
                           join f in db.Folders on g.FolderId equals f.Id
                           where f.Path.StartsWith(path)
                               && g.DeletedUtc == null
                               && g.PublishedVersionNumber == null
                               && (g.Status == GuideStatus.Published || g.Status == GuideStatus.Archived)
                               && !db.Folders.Any(a => a.Id != payload.FolderId && a.RequiredApprovals > 0 && f.Path.StartsWith(a.Path))
                           orderby g.Id
                           select g.Id)
            .Take(PublishExistingGuidesJob.BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var id in batch)
        {
            await reviews.PublishCurrentAsync(id, cancellationToken);
        }

        // ADR 0074: pages its readers could see keep what they saw too.
        var pages = await (from p in db.Pages.AsNoTracking()
                           join f in db.Folders on p.FolderId equals f.Id
                           where f.Path.StartsWith(path)
                               && p.DeletedUtc == null
                               && p.PublishedVersionNumber == null
                               && (p.Status == GuideStatus.Published || p.Status == GuideStatus.Archived)
                               && !db.Folders.Any(a => a.Id != payload.FolderId && a.RequiredApprovals > 0 && f.Path.StartsWith(a.Path))
                           orderby p.Id
                           select p.Id)
            .Take(PublishExistingGuidesJob.BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var id in pages)
        {
            await pageVersions.PublishCurrentAsync(id, cancellationToken);
        }

        if (batch.Count == PublishExistingGuidesJob.BatchSize || pages.Count == PublishExistingGuidesJob.BatchSize)
        {
            jobs.Enqueue(payload, workspaceId: context.WorkspaceId);
            await db.SaveChangesAsync(cancellationToken);
        }

        logger.LogInformation("{Count} guides and {Pages} pages below folder {FolderId} keep what their readers saw as their published version.", batch.Count, pages.Count, payload.FolderId);
    }
}
