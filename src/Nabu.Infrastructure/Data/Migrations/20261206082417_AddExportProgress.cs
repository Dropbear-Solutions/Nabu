using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddExportProgress : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ExportFiles_RequestedByUserId",
                table: "ExportFiles");

            migrationBuilder.AddColumn<string>(
                name: "FailureReason",
                table: "ExportFiles",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Progress",
                table: "ExportFiles",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_ExportFiles_RequestedByUserId_Status",
                table: "ExportFiles",
                columns: new[] { "RequestedByUserId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ExportFiles_RequestedByUserId_Status",
                table: "ExportFiles");

            migrationBuilder.DropColumn(
                name: "FailureReason",
                table: "ExportFiles");

            migrationBuilder.DropColumn(
                name: "Progress",
                table: "ExportFiles");

            migrationBuilder.CreateIndex(
                name: "IX_ExportFiles_RequestedByUserId",
                table: "ExportFiles",
                column: "RequestedByUserId");
        }
    }
}
