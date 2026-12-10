using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Pages;

/// <summary>What a signed URL for a page's file serves: a block's image (or a rendition of it), video or file, with its name.</summary>
public sealed record PageMediaFile(PageBlockKind Kind, string? FileName);

/// <summary>
/// PAG-02 and SEC-15 (ADR 0080): decides, on every request, whether a signed URL for a page's file may still be served,
/// as <see cref="Guides.GuideMediaAuthorizer"/> does for guides. A valid signature is not enough: the URL's audience
/// must still be able to read the page (a person, or an active share link), and the blob must still be the file of a
/// block of the page as that audience reads it (COL-04: the published version for readers in a folder that requires
/// approvals), or a current rendition of such an image.
/// </summary>
public sealed class PageMediaAuthorizer(NabuDbContext db, IPermissionService permissions, PageReaders readers, IStepImageRenderer renderer, TimeProvider time)
{
    /// <param name="key">The blob key of the URL.</param>
    /// <param name="audience">The audience the URL was signed for.</param>
    /// <param name="context">The page the URL was signed for.</param>
    /// <param name="requestUserId">The signed-in person making the request, if any.</param>
    /// <returns>How to serve the blob; null when it must not be.</returns>
    public async Task<PageMediaFile?> FindAsync(string key, MediaAudience audience, MediaContext context, Guid? requestUserId, CancellationToken cancellationToken)
    {
        if (context.Kind != MediaContextKind.Page)
        {
            return null;
        }

        var page = await db.Pages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == context.Id && p.DeletedUtc == null, cancellationToken);
        if (page is null)
        {
            return null;
        }

        bool seesDraft;
        if (audience.Kind == MediaAudienceKind.User)
        {
            var level = requestUserId == audience.Id ? await permissions.GetLevelAsync(audience.Id, ItemRef.Page(page.Id), cancellationToken) : AccessLevel.None;
            if (level < AccessLevel.View)
            {
                return null;
            }

            seesDraft = level >= AccessLevel.Edit;
        }
        else
        {
            // COL-04: a link is for readers.
            if (!await LinkOpensAsync(audience.Id, page, requestUserId, cancellationToken))
            {
                return null;
            }

            seesDraft = false;
        }

        if (await readers.ReadAsync(page, seesDraft, cancellationToken) is not { } readable)
        {
            return null;
        }

        var files = readable.Blocks.Where(b => b.FileKey is not null && (b.Kind is PageBlockKind.Image or PageBlockKind.File || b is { Kind: PageBlockKind.Video, VideoProvider: VideoProvider.Upload })).ToList();
        if (files.FirstOrDefault(b => string.Equals(b.FileKey, key, StringComparison.Ordinal)) is { } block)
        {
            return new PageMediaFile(block.Kind, block.FileName);
        }

        if (!key.StartsWith(ImageRendition.Folder + "/", StringComparison.Ordinal))
        {
            return null;
        }

        // GEN-07 (ADR 0074): a smaller copy of one of the page's images, made by the current renderer.
        var version = renderer.Version;
        var source = await db.ImageRenditions.AsNoTracking()
            .Where(r => r.BlobKey == key && r.RendererVersion == version)
            .Select(r => r.SourceHash)
            .FirstOrDefaultAsync(cancellationToken);
        return source is not null && files.Any(b => b.Kind == PageBlockKind.Image && ImageSource.Hash(b.FileKey!, null).AsSpan().SequenceEqual(source))
            ? new PageMediaFile(PageBlockKind.Image, null)
            : null;
    }

    /// <summary>SHR-02, SHR-05 and ADM-03: whether the share link still opens the page for the person asking (or anyone).</summary>
    private async Task<bool> LinkOpensAsync(Guid linkId, Page page, Guid? requestUserId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var link = await (from l in db.ShareLinks.AsNoTracking()
                          join p in db.Pages on l.PageId equals p.Id
                          join w in db.Workspaces on p.WorkspaceId equals w.Id
                          where l.Id == linkId && l.PageId == page.Id
                          select new { l.Access, l.RevokedUtc, l.ExpiresUtc, w.AllowPublicLinks }).SingleOrDefaultAsync(cancellationToken);
        if (link is null)
        {
            return false;
        }

        var access = GuidePermissions.Effective(link.Access, link.AllowPublicLinks);
        WorkspaceRole? memberRole = null;
        if (access == LinkAccess.Workspace && requestUserId is { } userId)
        {
            memberRole = await db.WorkspaceMembers.AsNoTracking()
                .Where(m => m.WorkspaceId == page.WorkspaceId && m.UserId == userId)
                .Select(m => (WorkspaceRole?)m.Role)
                .SingleOrDefaultAsync(cancellationToken);
        }

        var active = link.RevokedUtc is null && (link.ExpiresUtc is null || link.ExpiresUtc > now);
        return GuidePermissions.ResolveLink(access, active, isDeleted: false, memberRole) >= AccessLevel.View;
    }
}
