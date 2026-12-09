using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class PageGuideVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "GuideVersionNumber",
                table: "PageBlocks",
                type: "int",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PageBlocks_GuideVersion",
                table: "PageBlocks",
                sql: "[GuideVersionNumber] IS NULL OR ([Kind] = 2 AND [GuideVersionNumber] > 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PageBlocks_GuideVersion",
                table: "PageBlocks");

            migrationBuilder.DropColumn(
                name: "GuideVersionNumber",
                table: "PageBlocks");
        }
    }
}
