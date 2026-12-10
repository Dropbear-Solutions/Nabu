using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Endpoints;
using Nabu.Web.Pages.Guides;

namespace Nabu.Web.Pages.Pages;

/// <summary>PAG-01 (ADR 0059): what the page viewer shows, as one reader reads it.</summary>
public sealed record PageContent(string Title, string OwnerName, DateTime UpdatedUtc, IReadOnlyList<PageContentBlock> Blocks, IReadOnlyList<TocEntry> Contents)
{
    /// <summary>COL-04 (ADR 0074): the reader gets nothing yet: the page waits for its first approval.</summary>
    public bool NotPublished { get; init; }

    /// <summary>COL-04: the published version the reader is shown, when it is not the page itself.</summary>
    public int? Version { get; init; }
}

/// <summary>PAG-04: an entry of the table of contents.</summary>
public sealed record TocEntry(string Anchor, string Text, int Level);

public abstract record PageContentBlock(Guid Id);

public sealed record PageHeading(Guid Id, int Level, string Text, string Anchor) : PageContentBlock(Id);

/// <summary>Rich text, stored sanitised (SEC-14).</summary>
public sealed record PageText(Guid Id, string Html) : PageContentBlock(Id);

/// <summary>PAG-01 (ADR 0074): a callout, shown as a guide's callouts are (EDT-07).</summary>
public sealed record PageCallout(Guid Id, Nabu.Core.Guides.CalloutStyle Style, string Html) : PageContentBlock(Id);

/// <summary>PAG-01 (ADR 0074): a line between two parts of the page.</summary>
public sealed record PageDivider(Guid Id) : PageContentBlock(Id);

/// <summary>
/// PAG-03: a guide, as its readers read it now (<see cref="GuideReaders"/>); or why they cannot: <see cref="Unavailable"/>
/// says so without naming the guide. PAG-03 (ADR 0074): <see cref="PinnedVersion"/> is the version a block is pinned to,
/// which does not change with the guide. ADR 0080: <see cref="EditorNote"/> tells someone who can edit the guide that
/// the page shows what its readers get, not the draft, which <see cref="DraftUrl"/> opens.
/// </summary>
public sealed record PageGuide(Guid Id, string Anchor, GuideContent? Guide, string? Unavailable, int? PinnedVersion = null) : PageContentBlock(Id)
{
    public string? EditorNote { get; init; }

    public string? DraftUrl { get; init; }
}

/// <summary>
/// PAG-02: a video. YouTube and Vimeo are shown behind a button: nothing loads from them until the reader asks.
/// An uploaded video plays from the page's own address.
/// </summary>
public sealed record PageVideo(Guid Id, VideoProvider? Provider, string? PlayerUrl, string? WatchUrl, string? FileUrl, string Caption) : PageContentBlock(Id)
{
    /// <summary>PAG-02 (ADR 0074): a YouTube or Vimeo video on a server that shows uploaded videos only.</summary>
    public bool Blocked { get; init; }
}

/// <summary>
/// PAG-02: an uploaded image. GEN-07 (ADR 0074): <see cref="SrcSet"/> and <see cref="Sizes"/> offer its renditions, as
/// a step's screenshot does, so a phone loads a small one.
/// </summary>
public sealed record PageImage(Guid Id, string? Url, int? Width, int? Height, string Alt, string? SrcSet = null, string? Sizes = null) : PageContentBlock(Id);

public sealed record PageFile(Guid Id, string? Url, string? FileName, long? Size, string Caption) : PageContentBlock(Id);

/// <summary>
/// The addresses a page's files are read from: the page's own (which check the reader's permission) or, SHR-02 for
/// pages (ADR 0074), those of a share link (which check the link). <see cref="Image"/> is an image block's at one of
/// <see cref="Core.Imaging.RenditionSizes"/> (GEN-07).
/// </summary>
public sealed record PageAddresses(Func<PageBlock, string?> File, Func<Guid, Guid, int, string> PinnedImage, Func<PageBlock, int, string?> Image)
{
    public static PageAddresses OfPage(Guid pageId) =>
        new(
            block => PageEndpoints.FileUrl(pageId, block),
            (blockId, rowId, size) => PageEndpoints.PinnedImagePath(pageId, blockId, rowId, size),
            (block, size) => PageEndpoints.ImageUrl($"/pages/{pageId}", block, size));

    public static PageAddresses OfLink(string token) =>
        new(
            block => SharedGuideEndpoints.BlockFileUrl(token, block),
            (blockId, rowId, size) => SharedGuideEndpoints.PinnedImagePath(token, blockId, rowId, size),
            (block, size) => PageEndpoints.ImageUrl($"/s/{token}", block, size));
}

/// <summary>Builds <see cref="PageContent"/> for one reader.</summary>
public sealed class PageContentBuilder(
    NabuDbContext db,
    PageReaders pageReaders,
    IPermissionService permissions,
    GuideReaders readers,
    Microsoft.Extensions.Options.IOptions<PageOptions> options,
    IStringLocalizer<SharedResource> l)
{
    public Task<PageContent> BuildAsync(PageAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        return BuildAsync(access.Page, access.UserId, access.CanEdit, PageAddresses.OfPage(access.Page.Id), cancellationToken, editorNotes: true);
    }

    /// <summary>
    /// SHR-02 for pages (ADR 0074): the page as a visitor reads it through its share link <paramref name="token"/>: as
    /// a reader (the published version in a folder that requires approvals), its files from the link's addresses. A
    /// link shares the page, not the guides on it: each shows only to a signed-in visitor who can read it in Nabu.
    /// </summary>
    public Task<PageContent> BuildForLinkAsync(Page page, string token, Guid? userId, CancellationToken cancellationToken) =>
        BuildAsync(page, userId, seesDraft: false, PageAddresses.OfLink(token), cancellationToken);

    private async Task<PageContent> BuildAsync(Page page, Guid? userId, bool seesDraft, PageAddresses addresses, CancellationToken cancellationToken, bool editorNotes = false)
    {
        var ownerName = await db.Users.Where(u => u.Id == page.OwnerId).Select(u => u.DisplayName).SingleAsync(cancellationToken);

        // COL-04 (ADR 0074): in a folder that requires approvals, readers get the version approved last, or nothing.
        if (await pageReaders.ReadAsync(page, seesDraft, cancellationToken) is not { } readable)
        {
            return new PageContent(l["Not published yet"], ownerName, page.UpdatedUtc, [], []) { NotPublished = true };
        }

        var blocks = readable.Blocks;
        var content = new List<PageContentBlock>(blocks.Count);
        var contents = new List<TocEntry>();
        var guideNumber = 0;
        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case PageBlockKind.Heading:
                {
                    var anchor = $"h-{block.Id:N}";
                    content.Add(new PageHeading(block.Id, block.Level ?? 2, block.Text, anchor));
                    contents.Add(new TocEntry(anchor, block.Text, block.Level ?? 2));
                    break;
                }

                case PageBlockKind.Text:
                    content.Add(new PageText(block.Id, block.Html));
                    break;

                case PageBlockKind.Callout:
                    content.Add(new PageCallout(block.Id, block.CalloutStyle ?? Nabu.Core.Guides.CalloutStyle.Note, block.Html));
                    break;

                case PageBlockKind.Divider:
                    content.Add(new PageDivider(block.Id));
                    break;

                case PageBlockKind.Guide when block.GuideId is { } guideId:
                {
                    var anchor = $"g{++guideNumber}-";
                    var (guide, unavailable, note) = await GuideAsync(userId, addresses, block, guideId, cancellationToken);
                    content.Add(new PageGuide(block.Id, anchor, guide, unavailable, block.GuideVersionNumber)
                    {
                        EditorNote = editorNotes ? note : null,
                        DraftUrl = editorNotes && note is not null ? $"/guides/{guideId}" : null,
                    });
                    if (guide is not null)
                    {
                        contents.Add(new TocEntry(anchor + "guide-title", guide.Title, 2));
                    }

                    break;
                }

                // PAG-02 (ADR 0074): a server that offers uploaded videos only shows none from YouTube or Vimeo.
                case PageBlockKind.Video when block.VideoProvider is VideoProvider.YouTube or VideoProvider.Vimeo && !options.Value.AllowExternalVideos:
                    content.Add(new PageVideo(block.Id, block.VideoProvider, null, null, null, block.Text) { Blocked = true });
                    break;

                case PageBlockKind.Video:
                    content.Add(block.VideoProvider is VideoProvider.YouTube or VideoProvider.Vimeo && block.VideoId is { } videoId
                        ? new PageVideo(block.Id, block.VideoProvider, VideoLinks.PlayerUrl(block.VideoProvider.Value, videoId), VideoLinks.WatchUrl(block.VideoProvider.Value, videoId), null, block.Text)
                        : new PageVideo(block.Id, block.VideoProvider, null, null, addresses.File(block), block.Text));
                    break;

                case PageBlockKind.Image:
                    content.Add(ImageOf(block, addresses));
                    break;

                case PageBlockKind.File:
                    content.Add(new PageFile(block.Id, addresses.File(block), block.FileName, block.FileSize, block.Text));
                    break;
            }
        }

        return new PageContent(readable.Title, ownerName, readable.UpdatedUtc, content, contents) { Version = readable.PublishedNumber };
    }

    /// <summary>GEN-07 (ADR 0074): an image block, with its renditions for <c>srcset</c> when its size is known.</summary>
    private static PageImage ImageOf(PageBlock block, PageAddresses addresses)
    {
        var url = addresses.File(block);
        if (url is null || block is not { Width: { } width and > 0, Height: > 0 })
        {
            return new PageImage(block.Id, url, block.Width, block.Height, block.Text);
        }

        return new PageImage(
            block.Id,
            url,
            block.Width,
            block.Height,
            block.Text,
            Guides.ResponsiveImage.SrcSet(width, size => addresses.Image(block, size)!),
            Guides.ResponsiveImage.Sizes(width));
    }

    /// <summary>
    /// PAG-03 and COL-04: the guide as its readers read it now: the version published last in a folder that requires
    /// approvals, nothing before the first (ADR 0080: for people who can edit the guide too, with a note for them, since
    /// a page always shows the guide's published version); the guide itself elsewhere; nothing (and no title) for someone
    /// who cannot see it. A block pinned to a version shows that version, to readers who may read it (ADR 0074).
    /// </summary>
    private async Task<(GuideContent? Guide, string? Unavailable, string? EditorNote)> GuideAsync(Guid? userId, PageAddresses addresses, PageBlock block, Guid guideId, CancellationToken cancellationToken)
    {
        var level = userId is { } reader ? await permissions.GetLevelAsync(reader, ItemRef.Guide(guideId), cancellationToken) : AccessLevel.None;
        var guide = level >= AccessLevel.View ? await db.Guides.AsNoTracking().SingleOrDefaultAsync(g => g.Id == guideId && g.DeletedUtc == null, cancellationToken) : null;
        if (guide is null)
        {
            // One answer for a guide the reader may not see and one that is gone: nothing about it shows.
            return (null, l["The guide shown here is not available to you."], null);
        }

        if (block.GuideVersionNumber is { } number)
        {
            var version = await readers.VersionAsync(guide, number, level >= AccessLevel.Edit, cancellationToken);
            return version is null
                ? (null, l["The version of the guide shown here is not available to you."], null)
                : (await GuideContent.LoadAsync(db, guide, version, (step, size) => addresses.PinnedImage(block.Id, step.Id, size), cancellationToken), null, null);
        }

        // PAG-03 (ADR 0080): what the guide's readers get, whoever reads the page; its screenshots as that version showed
        // them, from the page's address for the block (the guide's own would give its editors the draft's).
        var readable = await readers.ReadAsync(guide, seesDraft: false, cancellationToken);
        var canEdit = level >= AccessLevel.Edit;
        if (readable is null)
        {
            return (null, l["The guide shown here is waiting for approval."], canEdit ? l["Readers see this note until a version of the guide is approved."].Value : null);
        }

        return readable.PublishedNumber is null
            ? (await GuideContent.LoadAsync(db, guide, readable, (step, size) => GuideImageEndpoints.StepImagePath(guide.Id, step.Id, size), cancellationToken), null, null)
            : (await GuideContent.LoadAsync(db, guide, readable, (step, size) => addresses.PinnedImage(block.Id, step.Id, size), cancellationToken), null,
                canEdit ? l["This is the version of the guide approved last, which readers see. Its draft may have changes."].Value : null);
    }
}
