using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <summary>
    /// L10N-03: guides and pages store the language they are written in. Existing ones take their owner's profile
    /// language, which is the language Nabu wrote their step text in (ADR 0029); anything left over is "en".
    /// </summary>
    public partial class GuideAndPageLanguage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Language",
                table: "Pages",
                type: "varchar(35)",
                unicode: false,
                maxLength: 35,
                nullable: false,
                defaultValue: "en");

            migrationBuilder.AddColumn<string>(
                name: "Language",
                table: "Guides",
                type: "varchar(35)",
                unicode: false,
                maxLength: 35,
                nullable: false,
                defaultValue: "en");

            migrationBuilder.Sql("""
                UPDATE g SET g.[Language] = u.[Culture]
                FROM [Guides] AS g INNER JOIN [AspNetUsers] AS u ON u.[Id] = g.[OwnerId]
                WHERE u.[Culture] IS NOT NULL AND LEN(u.[Culture]) BETWEEN 2 AND 35;
                UPDATE p SET p.[Language] = u.[Culture]
                FROM [Pages] AS p INNER JOIN [AspNetUsers] AS u ON u.[Id] = p.[OwnerId]
                WHERE u.[Culture] IS NOT NULL AND LEN(u.[Culture]) BETWEEN 2 AND 35;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Language",
                table: "Pages");

            migrationBuilder.DropColumn(
                name: "Language",
                table: "Guides");
        }
    }
}
