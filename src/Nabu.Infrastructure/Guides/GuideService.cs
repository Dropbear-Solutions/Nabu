using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Localization;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Guides;

/// <summary>Changes to a guide's own fields (EDT-04; L10N-03 for its language). Null leaves a field as it is.</summary>
public sealed record GuideChanges(string? Title = null, string? DescriptionHtml = null, GuideStatus? Status = null, string? Language = null);

/// <summary>
/// Commands on guides. Callers pass a <see cref="GuideAccess"/> from <see cref="IPermissionService"/>; each command
/// checks the permission it needs again, so a missing policy on an endpoint cannot open a hole.
/// </summary>
public sealed class GuideService(
    NabuDbContext db,
    RichTextSanitizer sanitizer,
    FolderService folders,
    IPermissionService permissions,
    IDomainEvents events,
    Privacy.RedactionReviewService reviews,
    VersionBaseline baseline,
    ApprovalPolicy approvals,
    ReviewService approvalReviews,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<GuideService> logger)
{
    public const string UntitledTitle = "Untitled guide";

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Creates an empty draft guide owned by <paramref name="ownerId"/> (EDT-03, LIB-01 "New manual guide"), in
    /// <paramref name="folderId"/> when the person may add guides there (LIB-03), otherwise in their personal space.
    /// </summary>
    public async Task<OperationResult<Guide>> CreateAsync(Guid workspaceId, Guid ownerId, WorkspaceRole role, string? title, string? descriptionHtml, CancellationToken cancellationToken, Guid? folderId = null)
    {
        if (!WorkspacePermissions.CanRecord(role))
        {
            return OperationResult<Guide>.Fail(l["Viewers cannot create guides."]);
        }

        if (folderId is { } target && !(await db.Folders.AnyAsync(f => f.Id == target && f.WorkspaceId == workspaceId && f.DeletedUtc == null, cancellationToken)
            && await permissions.CanCreateInAsync(ownerId, target, cancellationToken)))
        {
            return OperationResult<Guide>.Fail(l["You cannot add guides to this folder."]);
        }

        var cleanTitle = string.IsNullOrWhiteSpace(title) ? l["Untitled guide"].Value : title;
        if (ValidateTitle(cleanTitle, out cleanTitle) is { } titleError)
        {
            return OperationResult<Guide>.Fail(titleError);
        }

        if (ValidateDescription(descriptionHtml, out var description) is { } descriptionError)
        {
            return OperationResult<Guide>.Fail(descriptionError);
        }

        var guide = new Guide
        {
            WorkspaceId = workspaceId,
            OwnerId = ownerId,
            FolderId = folderId ?? await folders.EnsurePersonalFolderAsync(workspaceId, ownerId, cancellationToken),
            Title = cleanTitle,
            // L10N-03: written in its author's language.
            Language = GuideLanguages.For(await db.Users.Where(u => u.Id == ownerId).Select(u => u.Culture).SingleOrDefaultAsync(cancellationToken)),
            DescriptionHtml = description.Html,
            DescriptionText = description.Text,
            CreatedUtc = Now,
            UpdatedUtc = Now,
        };
        db.Guides.Add(guide);
        events.Raise(new GuideCreated(guide.Id, guide.Title, GuideSources.Editor) { WorkspaceId = workspaceId, ActorUserId = ownerId });
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Guide {GuideId} created in workspace {WorkspaceId} by {UserId}.", guide.Id, workspaceId, ownerId);
        return OperationResult<Guide>.Ok(guide);
    }

    /// <summary>EDT-04 and EDT-05: changes the title, description or status if nobody else saved since <paramref name="rowVersion"/>.</summary>
    public async Task<ChangeResult> UpdateAsync(GuideAccess access, GuideChanges changes, byte[] rowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(changes);
        if (!access.CanEdit)
        {
            return ChangeResult.Invalid(l["You cannot edit this guide."]);
        }

        var guide = access.Guide;
        var (previousTitle, previousDescription, previousStatus, previousLanguage) = (guide.Title, guide.DescriptionHtml, guide.Status, guide.Language);
        if (changes.Title is not null)
        {
            if (ValidateTitle(changes.Title, out var title) is { } error)
            {
                return ChangeResult.Invalid(error);
            }

            guide.Title = title;
        }

        if (changes.DescriptionHtml is not null)
        {
            if (ValidateDescription(changes.DescriptionHtml, out var description) is { } error)
            {
                return ChangeResult.Invalid(error);
            }

            guide.DescriptionHtml = description.Html;
            guide.DescriptionText = description.Text;
        }

        if (changes.Language is not null)
        {
            // L10N-03: a culture .NET knows, stored by its canonical name ("pt-br" becomes "pt-BR").
            if (GuideLanguages.Normalize(changes.Language) is not { } language)
            {
                return ChangeResult.Invalid(l["Choose a language by its code, such as en, fr or pt-BR."]);
            }

            guide.Language = language;
        }

        if (changes.Status is { } status)
        {
            if (!Enum.IsDefined(status))
            {
                return ChangeResult.Invalid(l["Unknown status."]);
            }

            if (status != guide.Status && await approvals.RequiredForFolderAsync(guide.FolderId, cancellationToken) > 0)
            {
                // COL-04 (ADR 0058): with approvals, a review publishes a guide and puts it in review; going back to
                // Draft takes the published version away from its readers.
                if (status is GuideStatus.Published or GuideStatus.InReview)
                {
                    return ChangeResult.Invalid(l["This guide's folder requires approvals: send the guide for review to publish it."]);
                }

                if (status == GuideStatus.Draft)
                {
                    guide.PublishedVersionNumber = null;
                    guide.PublishedUtc = null;
                }
            }

            guide.Status = status;
        }

        guide.UpdatedUtc = Now;
        db.Entry(guide).Property(g => g.RowVersion).OriginalValue = rowVersion;
        RaiseChanges(access, previousTitle, previousDescription, previousStatus, previousLanguage);

        // EDT-12 (ADR 0057): a guide without versions keeps how it was before this first change.
        await baseline.EnsureAsync(guide.Id, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Nothing was saved, so neither were the staged events: drop them with the rest of the unit of work.
            db.ChangeTracker.Clear();
            return ChangeResult.Conflict;
        }

        var rowVersionSaved = guide.RowVersion;
        if (guide.Status == GuideStatus.Published && previousStatus != GuideStatus.Published)
        {
            await KeepPublishedVersionAsync(guide.Id, access.UserId, cancellationToken);
        }

        return ChangeResult.Saved(rowVersionSaved);
    }

    /// <summary>
    /// EDT-12 (ADR 0057): a guide published here (in a folder without approvals: one with them refuses the status)
    /// gets a version of how it was published. The guide is published already, so a failure is logged, not answered.
    /// </summary>
    private async Task KeepPublishedVersionAsync(Guid guideId, Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            await approvalReviews.KeepPublishedAsync(guideId, userId, cancellationToken);
        }
#pragma warning disable CA1031 // Publishing matters more than its entry in the history.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            logger.LogWarning(ex, "Guide {GuideId} was published, but its published version could not be kept.", guideId);
        }
    }

    /// <summary>Raises the events for what <see cref="UpdateAsync"/> actually changed (nothing for a save that changed nothing).</summary>
    private void RaiseChanges(GuideAccess access, string previousTitle, string previousDescription, GuideStatus previousStatus, string previousLanguage)
    {
        var guide = access.Guide;
        List<string> fields = [];
        if (!string.Equals(guide.Title, previousTitle, StringComparison.Ordinal))
        {
            fields.Add("title");
        }

        if (!string.Equals(guide.DescriptionHtml, previousDescription, StringComparison.Ordinal))
        {
            fields.Add("description");
        }

        if (!string.Equals(guide.Language, previousLanguage, StringComparison.Ordinal))
        {
            fields.Add("language");
        }

        if (fields.Count > 0)
        {
            events.Raise(new GuideUpdated(guide.Id, guide.Title, fields) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId });
        }

        if (guide.Status != previousStatus)
        {
            events.Raise(new GuideStatusChanged(guide.Id, guide.Title, previousStatus.ToString(), guide.Status.ToString()) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId });
            if (guide.Status == GuideStatus.Published)
            {
                events.Raise(new GuidePublished(guide.Id, guide.Title) { WorkspaceId = guide.WorkspaceId, ActorUserId = access.UserId });

                // PRV-07 (ADR 0043): publishing ends the redaction review of the guide's screenshots.
                reviews.EndReviewOnPublish(guide.Id);
            }
        }
    }

    private string? ValidateTitle(string input, out string title)
    {
        title = string.Join(' ', input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (title.Length == 0)
        {
            return l["Enter a title."];
        }

        if (title.Any(char.IsControl))
        {
            return l["The title contains characters that are not allowed."];
        }

        return title.Length > Guide.TitleMaxLength ? l["Use at most {0} characters for the title.", Guide.TitleMaxLength].Value : null;
    }

    private string? ValidateDescription(string? html, out RichText description)
    {
        description = RichText.Empty;
        if (html is null)
        {
            return null;
        }

        if (html.Length > Guide.DescriptionMaxLength * 2)
        {
            return l["The description is too long."];
        }

        description = sanitizer.Sanitize(html);
        return description.Text.Length > Guide.DescriptionMaxLength || description.Html.Length > Guide.DescriptionMaxLength * 2
            ? l["The description is too long."].Value
            : null;
    }
}
