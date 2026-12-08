using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class WorkspaceEmbedSites : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EmbedOrigins",
                table: "Workspaces",
                type: "varchar(2000)",
                unicode: false,
                maxLength: 2000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EmbedOrigins",
                table: "Workspaces");
        }
    }
}
