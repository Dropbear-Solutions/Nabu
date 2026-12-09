using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <summary>
    /// LIB-02 and NFR-03 (ADR 0080): every word of a page in <c>PageSearchTexts</c>, filled for the pages there are and
    /// kept up to date by two triggers (<see cref="SearchTextTriggers"/>), as a guide's are in <c>Guides.SearchText</c>
    /// (ADR 0070). The full-text index on it is made when the server next starts (<see cref="FullTextSearch"/>).
    /// </summary>
    public partial class PageSearchText : Migration
    {
        /// <summary>Sets the words of the pages <c>p</c> that the condition after it picks; <see cref="Merge"/> ends it.</summary>
        private const string Words = """
            MERGE [PageSearchTexts] WITH (HOLDLOCK) AS t
            USING (
                SELECT p.[Id], CONCAT_WS(N' ', p.[Title], w.[Text]) AS [SearchText]
                FROM [Pages] AS p
                OUTER APPLY (
                    SELECT STRING_AGG(CAST(CONCAT_WS(N' ', b.[Text], b.[FileName]) AS nvarchar(max)), N' ') WITHIN GROUP (ORDER BY b.[SortOrder]) AS [Text]
                    FROM [PageBlocks] AS b
                    WHERE b.[PageId] = p.[Id]) AS w
            """;

        /// <summary>Ends <see cref="Words"/>, after the condition that picks the pages.</summary>
        private const string Merge = """
            ) AS s ON t.[PageId] = s.[Id]
            WHEN MATCHED THEN UPDATE SET [SearchText] = s.[SearchText]
            WHEN NOT MATCHED THEN INSERT ([PageId], [SearchText]) VALUES (s.[Id], s.[SearchText]);
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE [PageSearchTexts] (
                    [PageId] uniqueidentifier NOT NULL CONSTRAINT [PK_PageSearchTexts] PRIMARY KEY,
                    [SearchText] nvarchar(max) NOT NULL,
                    CONSTRAINT [FK_PageSearchTexts_Pages_PageId] FOREIGN KEY ([PageId]) REFERENCES [Pages] ([Id]) ON DELETE CASCADE);
                """);
            migrationBuilder.Sql(Words + Merge);
            migrationBuilder.Sql($"""
                CREATE TRIGGER [TR_Pages_SearchText] ON [Pages] AFTER INSERT, UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF NOT UPDATE([Title]) RETURN;
                    {Words}
                    WHERE p.[Id] IN (SELECT [Id] FROM inserted)
                    {Merge}
                END
                """);
            migrationBuilder.Sql($"""
                CREATE TRIGGER [TR_PageBlocks_SearchText] ON [PageBlocks] AFTER INSERT, UPDATE, DELETE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted) AND EXISTS (SELECT 1 FROM deleted)
                        AND NOT (UPDATE([Text]) OR UPDATE([FileName]) OR UPDATE([PageId]) OR UPDATE([SortOrder])) RETURN;
                    {Words}
                    WHERE p.[Id] IN (SELECT [PageId] FROM inserted UNION SELECT [PageId] FROM deleted)
                    {Merge}
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_PageBlocks_SearchText];");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_Pages_SearchText];");
            migrationBuilder.Sql(
                """
                IF EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE [object_id] = OBJECT_ID(N'PageSearchTexts'))
                    DROP FULLTEXT INDEX ON [PageSearchTexts];
                """,
                suppressTransaction: true);
            migrationBuilder.Sql("DROP TABLE IF EXISTS [PageSearchTexts];");
        }
    }
}
