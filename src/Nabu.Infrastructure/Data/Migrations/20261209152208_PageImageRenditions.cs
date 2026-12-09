using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class PageImageRenditions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "ImageSourceHash",
                table: "PageBlocks",
                type: "binary(32)",
                fixedLength: true,
                maxLength: 32,
                nullable: true,
                computedColumnSql: "CASE WHEN [Kind] = 4 AND [FileKey] IS NOT NULL THEN CAST(HASHBYTES('SHA2_256', [FileKey] + NCHAR(10)) AS binary(32)) END",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "IX_PageBlocks_ImageSourceHash",
                table: "PageBlocks",
                column: "ImageSourceHash");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PageBlocks_ImageSourceHash",
                table: "PageBlocks");

            migrationBuilder.DropColumn(
                name: "ImageSourceHash",
                table: "PageBlocks");
        }
    }
}
