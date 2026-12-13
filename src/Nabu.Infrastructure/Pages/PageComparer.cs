using Nabu.Core.Guides;
using Nabu.Core.Pages;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Pages;

/// <summary>
/// One block in a comparison of two versions of a page. <see cref="Text"/> compares its plain text word by word (a
/// heading's, a text's or a callout's words, an image's or a file's caption); <see cref="FormattingChanged"/> says
/// the rich text changed where the words did not. <see cref="FileChanged"/> says an image, video or file block holds
/// another file; <see cref="ContentChanged"/> that what else it shows changed: the guide or the guide version, the
/// video, or a heading's level.
/// </summary>
public sealed record PageBlockDiff(
    Guid Id,
    RowChange Change,
    PageBlockKind Kind,
    TextDiff Text,
    bool FormattingChanged,
    bool FileChanged,
    bool ContentChanged,
    bool HasBeforeImage,
    bool HasAfterImage,
    CalloutStyle? BeforeStyle,
    CalloutStyle? AfterStyle);

/// <summary>EDT-12 for pages (ADR 0074): two states of a page compared: its title and every block, in the newer order.</summary>
public sealed record PageVersionDiff(TextDiff Title, IReadOnlyList<PageBlockDiff> Blocks)
{
    public bool Changed => Title.Changed || Blocks.Any(b => b.Change != RowChange.Same);
}

/// <summary>
/// EDT-12 for pages (ADR 0074, as ADR 0057 for guides): compares two snapshots of a page with the guides'
/// <see cref="VersionComparer"/>: blocks are matched by id, texts compared word by word.
/// </summary>
public static class PageComparer
{
    public static PageVersionDiff Compare(PageSnapshot before, PageSnapshot after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        // A block kept without its id (none should be) cannot be matched: it counts as removed and added.
        var blocks = VersionComparer.Match(Ids(before), Ids(after))
            .Select(m => m switch
            {
                { Before: { } b, After: { } a } => Both(before.Blocks[b], after.Blocks[a], m.Moved),
                { After: { } a } => Added(after.Blocks[a]),
                _ => Removed(before.Blocks[m.Before!.Value]),
            })
            .ToList();
        return new PageVersionDiff(VersionComparer.Words(before.Title, after.Title), blocks);
    }

    private static Guid[] Ids(PageSnapshot snapshot) => [.. snapshot.Blocks.Select(b => b.Id ?? Guid.NewGuid())];

    private static bool IsImage(PageSnapshotBlock block) => block is { Kind: PageBlockKind.Image, FileKey: not null };

    private static PageBlockDiff Added(PageSnapshotBlock block) => new(
        block.Id ?? Guid.Empty, RowChange.Added, block.Kind, VersionComparer.Words(string.Empty, block.Text), false, false, false,
        false, IsImage(block), null, block.CalloutStyle);

    private static PageBlockDiff Removed(PageSnapshotBlock block) => new(
        block.Id ?? Guid.Empty, RowChange.Removed, block.Kind, VersionComparer.Words(block.Text, string.Empty), false, false, false,
        IsImage(block), false, block.CalloutStyle, null);

    private static PageBlockDiff Both(PageSnapshotBlock before, PageSnapshotBlock after, bool moved)
    {
        var text = VersionComparer.Words(before.Text, after.Text);
        var formatting = !text.Changed && !string.Equals(before.Html, after.Html, StringComparison.Ordinal);
        var file = !string.Equals(before.FileKey, after.FileKey, StringComparison.Ordinal)
            || !string.Equals(before.FileName, after.FileName, StringComparison.Ordinal);
        var content = before.Kind != after.Kind
            || before.Level != after.Level
            || before.GuideId != after.GuideId
            || before.GuideVersionNumber != after.GuideVersionNumber
            || before.VideoProvider != after.VideoProvider
            || !string.Equals(before.VideoId, after.VideoId, StringComparison.Ordinal);
        var changed = text.Changed || formatting || file || content || before.CalloutStyle != after.CalloutStyle;
        var change = moved ? RowChange.Moved : changed ? RowChange.Changed : RowChange.Same;
        return new PageBlockDiff(
            after.Id ?? Guid.Empty, change, after.Kind, text, formatting, file, content,
            IsImage(before), IsImage(after), before.CalloutStyle, after.CalloutStyle);
    }
}
