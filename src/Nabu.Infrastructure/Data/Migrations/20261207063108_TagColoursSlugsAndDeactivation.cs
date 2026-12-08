using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class TagColoursSlugsAndDeactivation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Columns only, all empty for existing rows. LIB-04: tag colours (null is the neutral colour). USR-11 (ADR
            // 0034): workspace slugs, given to existing workspaces from their names when the server starts. USR-08 (ADR
            // 0035): when a member, or a whole account, was deactivated; nobody is deactivated by the upgrade.
            migrationBuilder.AddColumn<string>(
                name: "Slug",
                table: "Workspaces",
                type: "varchar(60)",
                unicode: false,
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeactivatedUtc",
                table: "WorkspaceMembers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Colour",
                table: "Tags",
                type: "varchar(20)",
                unicode: false,
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeactivatedUtc",
                table: "AspNetUsers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Workspaces_Slug",
                table: "Workspaces",
                column: "Slug",
                unique: true,
                filter: "[Slug] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Workspaces_Slug",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "Slug",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "DeactivatedUtc",
                table: "WorkspaceMembers");

            migrationBuilder.DropColumn(
                name: "Colour",
                table: "Tags");

            migrationBuilder.DropColumn(
                name: "DeactivatedUtc",
                table: "AspNetUsers");
        }
    }
}
