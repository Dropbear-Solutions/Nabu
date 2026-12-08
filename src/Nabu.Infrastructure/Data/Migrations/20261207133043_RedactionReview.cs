using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class RedactionReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OriginalBlobKey",
                table: "Steps",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Steps_OriginalBlobKey",
                table: "Steps",
                column: "OriginalBlobKey",
                filter: "[OriginalBlobKey] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Steps_OriginalBlobKey",
                table: "Steps");

            migrationBuilder.DropColumn(
                name: "OriginalBlobKey",
                table: "Steps");
        }
    }
}
