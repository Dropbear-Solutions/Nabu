using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <summary>
    /// NFR-03 (ADR 0070): every word of a guide in <c>Guides.SearchText</c>, filled for the guides there are and kept up
    /// to date by two triggers (<see cref="SearchTextTriggers"/>). The full-text index moves to that column when the
    /// server next starts (<see cref="FullTextSearch"/>).
    /// </summary>
    public partial class GuideSearchText : Migration
    {
        /// <summary>Sets the words of the guides <c>g</c> that the statement it starts goes on to pick.</summary>
        private const string Words = """
            UPDATE g SET [SearchText] = CONCAT_WS(N' ', g.[Title], g.[DescriptionText], w.[Text])
            FROM [Guides] AS g
            OUTER APPLY (
                SELECT STRING_AGG(CAST(s.[InstructionText] AS nvarchar(max)), N' ') WITHIN GROUP (ORDER BY s.[SortOrder]) AS [Text]
                FROM [Steps] AS s
                WHERE s.[GuideId] = g.[Id] AND s.[DeletedUtc] IS NULL) AS w
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE [Guides] ADD [SearchText] nvarchar(max) NOT NULL CONSTRAINT [DF_Guides_SearchText] DEFAULT N'';");
            migrationBuilder.Sql(Words + ";");
            migrationBuilder.Sql($"""
                CREATE TRIGGER [TR_Guides_SearchText] ON [Guides] AFTER INSERT, UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF NOT (UPDATE([Title]) OR UPDATE([DescriptionText])) RETURN;
                    {Words}
                    WHERE g.[Id] IN (SELECT [Id] FROM inserted);
                END
                """);
            migrationBuilder.Sql($"""
                CREATE TRIGGER [TR_Steps_SearchText] ON [Steps] AFTER INSERT, UPDATE, DELETE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted) AND EXISTS (SELECT 1 FROM deleted)
                        AND NOT (UPDATE([InstructionText]) OR UPDATE([DeletedUtc]) OR UPDATE([GuideId]) OR UPDATE([SortOrder])) RETURN;
                    {Words}
                    WHERE g.[Id] IN (SELECT [GuideId] FROM inserted UNION SELECT [GuideId] FROM deleted);
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_Steps_SearchText];");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_Guides_SearchText];");
            migrationBuilder.Sql("ALTER TABLE [Guides] DROP CONSTRAINT IF EXISTS [DF_Guides_SearchText]; ALTER TABLE [Guides] DROP COLUMN IF EXISTS [SearchText];");
        }
    }
}
