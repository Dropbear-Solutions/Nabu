using System.Text.Json;
using System.Text.Json.Serialization;
using Nabu.Core.Guides;
using Nabu.Core.Pages;

namespace Nabu.Infrastructure.Pages;

/// <summary>
/// One block of a <see cref="PageSnapshot"/>: every field a page block has, and (ADR 0074, for versions) its ID, so a
/// version's files are served at the block's address and a restore keeps the blocks' identity.
/// </summary>
public sealed record PageSnapshotBlock(
    PageBlockKind Kind,
    string Html,
    string Text,
    int? Level = null,
    Guid? GuideId = null,
    int? GuideVersionNumber = null,
    CalloutStyle? CalloutStyle = null,
    VideoProvider? VideoProvider = null,
    string? VideoId = null,
    string? FileKey = null,
    string? FileName = null,
    string? ContentType = null,
    long? FileSize = null,
    int? Width = null,
    int? Height = null,
    Guid? Id = null);

/// <summary>
/// PAG-05 and EDT-12 (ADR 0074): a page's title and blocks as they are at one moment, kept as JSON by page templates and
/// page versions. Stored
/// files are referred to by their content keys, so a snapshot shares them with the page (ADR 0027); whatever keeps a
/// snapshot also records its <see cref="FileKeys"/> for the storage clean-up.
/// </summary>
public sealed record PageSnapshot(string Title, IReadOnlyList<PageSnapshotBlock> Blocks)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static PageSnapshot Of(Page page, IEnumerable<PageBlock> blocks)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(blocks);
        return new(page.Title, [.. blocks.OrderBy(b => b.SortOrder).Select(b => new PageSnapshotBlock(
            b.Kind, b.Html, b.Text, b.Level, b.GuideId, b.GuideVersionNumber, b.CalloutStyle, b.VideoProvider, b.VideoId,
            b.FileKey, b.FileName, b.ContentType, b.FileSize, b.Width, b.Height, b.Id))]);
    }

    /// <summary>The stored files the blocks use, each once.</summary>
    public IReadOnlyList<string> FileKeys =>
        [.. Blocks.Where(b => b.FileKey is not null).Select(b => b.FileKey!).Distinct(StringComparer.Ordinal)];

    /// <summary>New blocks of <paramref name="pageId"/> with this snapshot's content, in order.</summary>
    public IReadOnlyList<PageBlock> ToBlocks(Guid pageId, DateTime now, Func<PageSnapshotBlock, bool>? keep = null, bool keepIds = false) =>
        [.. Blocks.Where(b => keep?.Invoke(b) ?? true).Take(Page.MaxBlocks).Select((b, i) => new PageBlock
        {
            Id = keepIds && b.Id is { } id ? id : Guid.CreateVersion7(),
            PageId = pageId,
            SortOrder = i,
            Kind = b.Kind,
            Html = b.Html,
            Text = b.Text,
            Level = b.Level,
            GuideId = b.GuideId,
            GuideVersionNumber = b.GuideVersionNumber,
            CalloutStyle = b.CalloutStyle,
            VideoProvider = b.VideoProvider,
            VideoId = b.VideoId,
            FileKey = b.FileKey,
            FileName = b.FileName,
            ContentType = b.ContentType,
            FileSize = b.FileSize,
            Width = b.Width,
            Height = b.Height,
            CreatedUtc = now,
            UpdatedUtc = now,
        })];

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static PageSnapshot? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PageSnapshot>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
