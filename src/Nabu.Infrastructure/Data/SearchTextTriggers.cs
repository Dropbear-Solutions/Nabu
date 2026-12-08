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
}
