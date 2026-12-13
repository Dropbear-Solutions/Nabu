namespace Nabu.Infrastructure.Data;

/// <summary>
/// NFR-03 (ADR 0070): every word of a guide in one column, <c>Guides.SearchText</c>: its title, its description and the
/// text of each of its steps not in the trash (headings and callouts included). One full-text index on that column
/// answers a search with one lookup, where the title's and the steps' own indexes made SQL Server merge a match for
/// every step (most of a second for a word found in every guide). Two triggers, made by the migration
/// <c>GuideSearchText</c>, keep it up to date whatever writes the rows (EF, bulk updates, imports), so no code path can
/// forget it; EF does not map the column, and must know the triggers to save without an OUTPUT clause they refuse.
/// </summary>
public static class SearchTextTriggers
{
    public const string Guides = "TR_Guides_SearchText";
    public const string Steps = "TR_Steps_SearchText";

    /// <summary>
    /// NFR-03 and LIB-02 (ADR 0080): every word of a page, in <c>PageSearchTexts.SearchText</c>: its title and the text
    /// of each of its blocks (headings, rich text, callouts, captions, alternative text and file names). Kept up to
    /// date by these two triggers, made by the migration <c>PageSearchText</c>, as the guides' words are.
    /// </summary>
    public const string Pages = "TR_Pages_SearchText";

    /// <inheritdoc cref="Pages"/>
    public const string PageBlocks = "TR_PageBlocks_SearchText";

    /// <summary>
    /// ADR 0080: the table that holds each page's words, one row per page, with a full-text index of its own. A table
    /// beside <c>Pages</c> rather than a column of it, so that editing a block does not change the page's row version,
    /// which an open editor holds. EF does not map it.
    /// </summary>
    public const string PageTable = "PageSearchTexts";

    /// <summary>
    /// COL-04 (ADR 0058, amended 2026-12-10): the words of each guide's published version, one row per guide that has
    /// one, with a full-text index of its own, for the readers who read that version. Written by
    /// <see cref="PublishedSearchTexts"/> when a version is published (the version is compressed, so SQL cannot read it);
    /// <see cref="GuidesPublished"/> drops a row once its version is no longer the published one. EF does not map it.
    /// </summary>
    public const string GuidePublishedTable = "GuidePublishedSearchTexts";

    /// <summary>COL-04 (ADR 0074, as <see cref="GuidePublishedTable"/>): the words of each page's published version.</summary>
    public const string PagePublishedTable = "PagePublishedSearchTexts";

    /// <summary>
    /// COL-04: drops a guide's published words when another version, or none, becomes its published one, whatever
    /// changes the column; made by the migration <c>PublishedSearchTextCol04</c>.
    /// </summary>
    public const string GuidesPublished = "TR_Guides_PublishedSearchText";

    /// <inheritdoc cref="GuidesPublished"/>
    public const string PagesPublished = "TR_Pages_PublishedSearchText";
}
