using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <summary>
    /// ANL-01 (ADR 0080): how a guide was shown when it was read (all steps, step by step or text only). Readings from
    /// before have none.
    /// </summary>
    public partial class GuideViewMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "Mode",
                table: "GuideViews",
                type: "tinyint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Mode",
                table: "GuideViews");
        }
    }
}
