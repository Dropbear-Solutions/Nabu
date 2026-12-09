using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class BulkActionPages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ItemType",
                table: "BulkActionItems",
                type: "int",
                nullable: false,
                defaultValue: 1);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ItemType",
                table: "BulkActionItems");
        }
    }
}
