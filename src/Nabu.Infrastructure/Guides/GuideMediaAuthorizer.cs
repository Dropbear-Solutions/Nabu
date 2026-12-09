using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// SEC-15 and PRV-02: decides, on every request, whether a signed URL for guide content may still be served. A
/// valid signature is necessary but not enough: the blob must be a current image of the guide the URL names (ADR 0027:
/// a content-addressed blob can belong to many guides, so the URL's context names the one it is shown in), and the
/// URL's audience must still have access to that guide. PRV-07 (ADR 0043): stored screenshots themselves (with their
/// regions unblurred) are served only to the Owners and Admins of the guide's workspace, never through a share link;
/// editors get a rendition with every blur and redaction baked in.
/// </summary>
public sealed class GuideMediaAuthorizer(NabuDbContext db, IPermissionService permissions, IStepImageRenderer renderer, ApprovalPolicy approvals, TimeProvider time)
{
    private enum BlobRole
    {
        Original,
        Rendition,
    }

    /// <summary>Whether <paramref name="key"/> is guide content: an original (content-addressed or v0.1) or a rendition.</summary>
    public static bool IsGuideContent(string key) =>
        BlobKeys.IsContent(key)
        || key.StartsWith(ImageRendition.Folder + "/", StringComparison.Ordinal)
        || key.StartsWith(RekeyStepImagesJob.LegacyFolder + "/", StringComparison.Ordinal);

    /// <param name="key">A blob key for which <see cref="IsGuideContent"/> is true.</param>
    /// <param name="audience">The audience the URL was signed for.</param>
    /// <param name="context">The item the URL was signed for.</param>
    /// <param name="requestUserId">The signed-in person making the request, if any.</param>
    public async Task<bool> CanServeAsync(string key, MediaAudience audience, MediaContext context, Guid? requestUserId, CancellationToken cancellationToken)
    {
        if (context.Kind != MediaContextKind.Guide || await FindBlobAsync(context.Id, key, cancellationToken) is not { } role)
        {
            return false;
        }

        var guideId = context.Id;
        var required = AccessLevel.View;
        if (audience.Kind == MediaAudienceKind.User)
        {
            var level = requestUserId == audience.Id ? await permissions.GetLevelAsync(audience.Id, ItemRef.Guide(guideId), cancellationToken) : AccessLevel.None;
            if (level < required)
            {
                return false;
            }

            if (role == BlobRole.Rendition)
            {
                return level >= AccessLevel.Edit || await ReadersMaySeeAsync(guideId, key, cancellationToken);
            }

            return await IsWorkspaceAdminAsync(guideId, audience.Id, cancellationToken);
        }

        if (role == BlobRole.Original || !await ReadersMaySeeAsync(guideId, key, cancellationToken))
        {
            return false;
        }

        var link = await (from l in db.ShareLinks.AsNoTracking()
                          join g in db.Guides on l.GuideId equals g.Id
                          join w in db.Workspaces on g.WorkspaceId equals w.Id
                          where l.Id == audience.Id && l.GuideId == guideId
                          select new { l.Access, l.RevokedUtc, l.ExpiresUtc, g.DeletedUtc, g.WorkspaceId, w.AllowPublicLinks }).SingleOrDefaultAsync(cancellationToken);
        if (link is null || link.ExpiresUtc <= time.GetUtcNow().UtcDateTime)
        {
            // SHR-05: an expired link stops its images at once, as a revoked one does.
            return false;
        }

        // ADM-03 (ADR 0044): a link for anyone is for members only while the workspace does not allow links for anyone.
        var access = GuidePermissions.Effective(link.Access, link.AllowPublicLinks);
        WorkspaceRole? memberRole = null;
        if (access == LinkAccess.Workspace && requestUserId is { } userId)
        {
            memberRole = await db.WorkspaceMembers.AsNoTracking()
                .Where(m => m.WorkspaceId == link.WorkspaceId && m.UserId == userId)
                .Select(m => (WorkspaceRole?)m.Role)
                .SingleOrDefaultAsync(cancellationToken);
        }

        return GuidePermissions.ResolveLink(access, link.RevokedUtc is null, link.DeletedUtc is not null, memberRole) >= required;
    }

    /// <summary>
    /// COL-04 (ADR 0058): in a folder that requires approvals, readers (people who cannot edit the guide, and share
    /// links) get only the renditions of the version published for them, never those of the guide as it is now.
    /// PAG-03 (ADR 0080): or of an earlier version that was published to readers, which a page may pin
    /// (<see cref="GuideReaders.VersionAsync"/> lets readers read those, and nothing else).
    /// </summary>
    private async Task<bool> ReadersMaySeeAsync(Guid guideId, string key, CancellationToken cancellationToken)
    {
        var guide = await db.Guides.AsNoTracking().Where(g => g.Id == guideId).Select(g => new { g.FolderId, g.PublishedVersionNumber }).SingleOrDefaultAsync(cancellationToken);
        if (guide is null || await approvals.RequiredForFolderAsync(guide.FolderId, cancellationToken) == 0)
        {
            return guide is not null;
        }

        var version = renderer.Version;
        var published = guide.PublishedVersionNumber;
        return await (from r in db.ImageRenditions.AsNoTracking()
                      join i in db.GuideVersionImages.AsNoTracking() on r.SourceHash equals i.SourceHash
                      join v in db.GuideVersions.AsNoTracking() on i.VersionId equals v.Id
                      where r.BlobKey == key && r.RendererVersion == version && v.GuideId == guideId && !i.Redacted
                          && (v.Number == published
                              || v.Kind == GuideVersionKind.Published
                              || db.GuideReviews.Any(w => w.ItemId == guideId && w.State == GuideReviewState.Approved && w.VersionNumber == v.Number))
                      select r.BlobKey).AnyAsync(cancellationToken);
    }

    /// <summary>PRV-07: whether the person is an Owner or Admin of the guide's workspace (an active member).</summary>
    private async Task<bool> IsWorkspaceAdminAsync(Guid guideId, Guid userId, CancellationToken cancellationToken) =>
        await (from g in db.Guides.AsNoTracking()
               join m in db.WorkspaceMembers.AsNoTracking() on g.WorkspaceId equals m.WorkspaceId
               where g.Id == guideId && m.UserId == userId
               select (WorkspaceRole?)m.Role).SingleOrDefaultAsync(cancellationToken) >= WorkspaceRole.Admin;

    /// <summary>Whether <paramref name="key"/> is the original image of a step of the guide, or a current rendition of one.</summary>
    private async Task<BlobRole?> FindBlobAsync(Guid guideId, string key, CancellationToken cancellationToken)
    {
        if (!key.StartsWith(ImageRendition.Folder + "/", StringComparison.Ordinal))
        {
            return await db.Steps.AsNoTracking().AnyAsync(s => s.GuideId == guideId && (s.ImageBlobKey == key || s.OriginalBlobKey == key), cancellationToken)
                ? BlobRole.Original
                : null;
        }

        // A rendition made before a step's image or layers last changed may show a region that is now blurred: it is
        // served only while a step of this guide still looks exactly like it, and only from the current renderer.
        // EDT-12 (ADR 0057): or while a version of the guide shows it that way (renditions have every blur drawn in),
        // unless blurs were flattened into that screenshot since; only the guide's editors are given such addresses.
        var version = renderer.Version;
        var current = await (from r in db.ImageRenditions.AsNoTracking()
                             where r.BlobKey == key && r.RendererVersion == version
                             select db.Steps.Any(s => s.GuideId == guideId && s.ImageSourceHash == r.SourceHash)
                                 || db.GuideVersionImages.Any(v => v.GuideId == guideId && v.SourceHash == r.SourceHash && !v.Redacted))
            .SingleOrDefaultAsync(cancellationToken);
        return current ? BlobRole.Rendition : null;
    }
}
