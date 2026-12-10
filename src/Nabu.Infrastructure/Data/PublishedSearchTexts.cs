using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Pages;

namespace Nabu.Infrastructure.Data;

/// <summary>
/// COL-04 (ADR 0058, amended 2026-12-10): the words of a published version, for search. Readers of a guide or page in a
/// folder that requires approvals read its published version, so search must match them against its words, not the
/// draft's (<see cref="SearchTextTriggers.GuidePublishedTable"/>). The words are those <c>SearchText</c> holds for the
/// draft (ADR 0070, ADR 0080), taken from the version's snapshot: a version is compressed JSON, which SQL cannot read,
/// so they are written here when a version is published, and by <see cref="Guides.PublishedSearchTextJob"/> for
/// versions published before this existed. A row is only written while its version is still the published one.
/// </summary>
public static class PublishedSearchTexts
{
    /// <summary>A guide version's words: its title, its description and the text of each of its rows, in order.</summary>
    public static string Of(GuideSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Join([snapshot.Title, snapshot.DescriptionText, .. snapshot.Rows.Select(r => r.InstructionText)]);
    }

    /// <summary>A page version's words: its title, and each block's text and file name, in order.</summary>
    public static string Of(PageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Join([snapshot.Title, .. snapshot.Blocks.Select(b => Join([b.Text, b.FileName]))]);
    }

    /// <summary>Keeps <paramref name="text"/> as the words of version <paramref name="number"/> of the guide, if it is still its published one.</summary>
    public static Task WriteGuideAsync(NabuDbContext db, Guid guideId, int number, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.Database.ExecuteSqlAsync(
            $"""
            MERGE [GuidePublishedSearchTexts] WITH (HOLDLOCK) AS t
            USING (SELECT [Id], [PublishedVersionNumber] AS [Number] FROM [Guides] WHERE [Id] = {guideId} AND [PublishedVersionNumber] = {number}) AS s
            ON t.[GuideId] = s.[Id]
            WHEN MATCHED THEN UPDATE SET [VersionNumber] = s.[Number], [SearchText] = {text}
            WHEN NOT MATCHED THEN INSERT ([GuideId], [VersionNumber], [SearchText]) VALUES (s.[Id], s.[Number], {text});
            """,
            cancellationToken);
    }

    /// <summary>Keeps <paramref name="text"/> as the words of version <paramref name="number"/> of the page, if it is still its published one.</summary>
    public static Task WritePageAsync(NabuDbContext db, Guid pageId, int number, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.Database.ExecuteSqlAsync(
            $"""
            MERGE [PagePublishedSearchTexts] WITH (HOLDLOCK) AS t
            USING (SELECT [Id], [PublishedVersionNumber] AS [Number] FROM [Pages] WHERE [Id] = {pageId} AND [PublishedVersionNumber] = {number}) AS s
            ON t.[PageId] = s.[Id]
            WHEN MATCHED THEN UPDATE SET [VersionNumber] = s.[Number], [SearchText] = {text}
            WHEN NOT MATCHED THEN INSERT ([PageId], [VersionNumber], [SearchText]) VALUES (s.[Id], s.[Number], {text});
            """,
            cancellationToken);
    }

    /// <summary>Writes the words of the guide's published version <paramref name="number"/>, read from its stored snapshot.</summary>
    public static async Task WriteGuideAsync(NabuDbContext db, Guid guideId, int number, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var snapshot = await db.GuideVersions.AsNoTracking().Where(v => v.GuideId == guideId && v.Number == number).Select(v => v.Snapshot).SingleOrDefaultAsync(cancellationToken);
        if (snapshot is not null)
        {
            await WriteGuideAsync(db, guideId, number, Of(GuideSnapshots.Read(snapshot)), cancellationToken);
        }
    }

    /// <summary>Writes the words of the page's published version <paramref name="number"/>, read from its stored snapshot.</summary>
    public static async Task WritePageAsync(NabuDbContext db, Guid pageId, int number, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var snapshot = await db.PageVersions.AsNoTracking().Where(v => v.PageId == pageId && v.Number == number).Select(v => v.Snapshot).SingleOrDefaultAsync(cancellationToken);
        if (snapshot is not null)
        {
            await WritePageAsync(db, pageId, number, Of(PageVersionService.Read(snapshot)), cancellationToken);
        }
    }

    // As CONCAT_WS in the SearchText triggers: the parts that have text, with a space between them.
    private static string Join(IEnumerable<string?> parts) => string.Join(' ', parts.Where(p => !string.IsNullOrEmpty(p)));
}
