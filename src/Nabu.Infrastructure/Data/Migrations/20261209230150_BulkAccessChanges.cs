using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class BulkAccessChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Level",
                table: "BulkActions",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TargetTeamId",
                table: "BulkActions",
                type: "uniqueidentifier",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Level",
                table: "BulkActions");

            migrationBuilder.DropColumn(
                name: "TargetTeamId",
                table: "BulkActions");
        }
    }
}
