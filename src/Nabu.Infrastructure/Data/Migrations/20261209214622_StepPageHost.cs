using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class StepPageHost : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PageHost",
                table: "Steps",
                type: "nvarchar(253)",
                maxLength: 253,
                nullable: true,
                computedColumnSql: "CASE WHEN CHARINDEX(N'://', [PageUrl]) > 0 THEN CAST(LOWER(LEFT(SUBSTRING([PageUrl], CHARINDEX(N'://', [PageUrl]) + 3, 2048), PATINDEX(N'%[:/?#]%', SUBSTRING([PageUrl], CHARINDEX(N'://', [PageUrl]) + 3, 2048) + N'/') - 1)) AS nvarchar(253)) END",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "IX_Steps_PageHost_GuideId",
                table: "Steps",
                columns: new[] { "PageHost", "GuideId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Steps_PageHost_GuideId",
                table: "Steps");

            migrationBuilder.DropColumn(
                name: "PageHost",
                table: "Steps");
        }
    }
}
