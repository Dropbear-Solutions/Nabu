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
public sealed record PageContent(string Title, string OwnerName, DateTime UpdatedUtc, IReadOnlyList<PageContentBlock> Blocks, IReadOnlyList<TocEntry> Contents);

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
/// PAG-03: a guide, as this reader reads it now (<see cref="GuideReaders"/>); or why they cannot: <see cref="Unavailable"/>
/// says so without naming the guide. PAG-03 (ADR 0074): <see cref="PinnedVersion"/> is the version a block is pinned to,
/// which does not change with the guide.
/// </summary>
public sealed record PageGuide(Guid Id, string Anchor, GuideContent? Guide, string? Unavailable, int? PinnedVersion = null) : PageContentBlock(Id);

/// <summary>
/// PAG-02: a video. YouTube and Vimeo are shown behind a button: nothing loads from them until the reader asks.
/// An uploaded video plays from the page's own address.
/// </summary>
public sealed record PageVideo(Guid Id, VideoProvider? Provider, string? PlayerUrl, string? WatchUrl, string? FileUrl, string Caption) : PageContentBlock(Id)
{
    /// <summary>PAG-02 (ADR 0074): a YouTube or Vimeo video on a server that shows uploaded videos only.</summary>
    public bool Blocked { get; init; }
}

public sealed record PageImage(Guid Id, string? Url, int? Width, int? Height, string Alt) : PageContentBlock(Id);

public sealed record PageFile(Guid Id, string? Url, string? FileName, long? Size, string Caption) : PageContentBlock(Id);

/// <summary>Builds <see cref="PageContent"/> for one reader.</summary>
public sealed class PageContentBuilder(
    NabuDbContext db,
    PageService pages,
    IPermissionService permissions,
    GuideReaders readers,
    Microsoft.Extensions.Options.IOptions<PageOptions> options,
    IStringLocalizer<SharedResource> l)
{
    public async Task<PageContent> BuildAsync(PageAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var page = access.Page;
        var ownerName = await db.Users.Where(u => u.Id == page.OwnerId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
        var blocks = await pages.BlocksAsync(page.Id, cancellationToken);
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
                    var (guide, unavailable) = await GuideAsync(access.UserId, page.Id, block, guideId, cancellationToken);
                    content.Add(new PageGuide(block.Id, anchor, guide, unavailable, block.GuideVersionNumber));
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
                        : new PageVideo(block.Id, block.VideoProvider, null, null, PageEndpoints.FileUrl(page.Id, block), block.Text));
                    break;

                case PageBlockKind.Image:
                    content.Add(new PageImage(block.Id, PageEndpoints.FileUrl(page.Id, block), block.Width, block.Height, block.Text));
                    break;

                case PageBlockKind.File:
                    content.Add(new PageFile(block.Id, PageEndpoints.FileUrl(page.Id, block), block.FileName, block.FileSize, block.Text));
                    break;
            }
        }

        return new PageContent(page.Title, ownerName, page.UpdatedUtc, content, contents);
    }

    /// <summary>
    /// PAG-03 and COL-04: the guide as this reader reads it now: the draft for people who can edit it, the published
    /// version for its readers in a folder that requires approvals; nothing (and no title) for someone who cannot see it.
    /// A block pinned to a version shows that version, to readers who may read it (ADR 0074).
    /// </summary>
    private async Task<(GuideContent? Guide, string? Unavailable)> GuideAsync(Guid userId, Guid pageId, PageBlock block, Guid guideId, CancellationToken cancellationToken)
    {
        var level = await permissions.GetLevelAsync(userId, ItemRef.Guide(guideId), cancellationToken);
        var guide = level >= AccessLevel.View ? await db.Guides.AsNoTracking().SingleOrDefaultAsync(g => g.Id == guideId && g.DeletedUtc == null, cancellationToken) : null;
        if (guide is null)
        {
            // One answer for a guide the reader may not see and one that is gone: nothing about it shows.
            return (null, l["The guide shown here is not available to you."]);
        }

        if (block.GuideVersionNumber is { } number)
        {
            var version = await readers.VersionAsync(guide, number, level >= AccessLevel.Edit, cancellationToken);
            return version is null
                ? (null, l["The version of the guide shown here is not available to you."])
                : (await GuideContent.LoadAsync(db, guide, version, (step, size) => PageEndpoints.PinnedImagePath(pageId, block.Id, step.Id, size), cancellationToken), null);
        }

        var readable = await readers.ReadAsync(guide, level >= AccessLevel.Edit, cancellationToken);
        return readable is null
            ? (null, l["The guide shown here is waiting for approval."])
            : (await GuideContent.LoadAsync(db, guide, readable, (step, size) => GuideImageEndpoints.StepImagePath(guide.Id, step.Id, size), cancellationToken), null);
    }
}
