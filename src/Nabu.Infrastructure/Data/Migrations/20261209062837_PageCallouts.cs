using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class PageCallouts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CalloutStyle",
                table: "PageBlocks",
                type: "int",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PageBlocks_Callout",
                table: "PageBlocks",
                sql: "([Kind] = 6 AND [CalloutStyle] IS NOT NULL) OR ([Kind] <> 6 AND [CalloutStyle] IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PageBlocks_Callout",
                table: "PageBlocks");

            migrationBuilder.DropColumn(
                name: "CalloutStyle",
                table: "PageBlocks");
        }
    }
}
