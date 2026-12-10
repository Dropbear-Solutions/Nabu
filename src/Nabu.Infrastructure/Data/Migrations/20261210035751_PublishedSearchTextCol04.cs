using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <summary>
    /// COL-04 (ADR 0058, amended 2026-12-10): the words of published versions, for the readers who read them, in
    /// <c>GuidePublishedSearchTexts</c> and <c>PagePublishedSearchTexts</c> (<see cref="PublishedSearchTexts"/>). The
    /// versions are compressed, so the words are not computed here: <c>PublishedSearchTextJob</c> writes them for the
    /// versions published before, in the background, from the server's next start. Two triggers drop a row once its
    /// version is no longer the published one. The full-text indexes on the tables are made at start-up
    /// (<see cref="FullTextSearch"/>); the filtered indexes keep finding the few published items cheap.
    /// </summary>
    public partial class PublishedSearchTextCol04 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Pages_PublishedVersionNumber",
                table: "Pages",
                column: "PublishedVersionNumber",
                filter: "[PublishedVersionNumber] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Guides_PublishedVersionNumber",
                table: "Guides",
                column: "PublishedVersionNumber",
                filter: "[PublishedVersionNumber] IS NOT NULL");

            migrationBuilder.Sql("""
                CREATE TABLE [GuidePublishedSearchTexts] (
                    [GuideId] uniqueidentifier NOT NULL CONSTRAINT [PK_GuidePublishedSearchTexts] PRIMARY KEY,
                    [VersionNumber] int NOT NULL,
                    [SearchText] nvarchar(max) NOT NULL,
                    CONSTRAINT [FK_GuidePublishedSearchTexts_Guides_GuideId] FOREIGN KEY ([GuideId]) REFERENCES [Guides] ([Id]) ON DELETE CASCADE);
                """);
            migrationBuilder.Sql("""
                CREATE TABLE [PagePublishedSearchTexts] (
                    [PageId] uniqueidentifier NOT NULL CONSTRAINT [PK_PagePublishedSearchTexts] PRIMARY KEY,
                    [VersionNumber] int NOT NULL,
                    [SearchText] nvarchar(max) NOT NULL,
                    CONSTRAINT [FK_PagePublishedSearchTexts_Pages_PageId] FOREIGN KEY ([PageId]) REFERENCES [Pages] ([Id]) ON DELETE CASCADE);
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER [TR_Guides_PublishedSearchText] ON [Guides] AFTER UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF NOT UPDATE([PublishedVersionNumber]) RETURN;
                    DELETE t FROM [GuidePublishedSearchTexts] AS t
                    JOIN inserted AS i ON i.[Id] = t.[GuideId]
                    WHERE i.[PublishedVersionNumber] IS NULL OR i.[PublishedVersionNumber] <> t.[VersionNumber];
                END
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER [TR_Pages_PublishedSearchText] ON [Pages] AFTER UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF NOT UPDATE([PublishedVersionNumber]) RETURN;
                    DELETE t FROM [PagePublishedSearchTexts] AS t
                    JOIN inserted AS i ON i.[Id] = t.[PageId]
                    WHERE i.[PublishedVersionNumber] IS NULL OR i.[PublishedVersionNumber] <> t.[VersionNumber];
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_Pages_PublishedSearchText];");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_Guides_PublishedSearchText];");
            migrationBuilder.Sql(
                """
                IF EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE [object_id] = OBJECT_ID(N'PagePublishedSearchTexts'))
                    DROP FULLTEXT INDEX ON [PagePublishedSearchTexts];
                IF EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE [object_id] = OBJECT_ID(N'GuidePublishedSearchTexts'))
                    DROP FULLTEXT INDEX ON [GuidePublishedSearchTexts];
                """,
                suppressTransaction: true);
            migrationBuilder.Sql("DROP TABLE IF EXISTS [PagePublishedSearchTexts];");
            migrationBuilder.Sql("DROP TABLE IF EXISTS [GuidePublishedSearchTexts];");

            migrationBuilder.DropIndex(
                name: "IX_Pages_PublishedVersionNumber",
                table: "Pages");

            migrationBuilder.DropIndex(
                name: "IX_Guides_PublishedVersionNumber",
                table: "Guides");
        }
    }
}
