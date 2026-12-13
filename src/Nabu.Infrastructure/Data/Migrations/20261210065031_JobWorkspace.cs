using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class JobWorkspace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "WorkspaceId",
                table: "Jobs",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessages_Undelivered",
                table: "OutboxMessages",
                column: "OccurredUtc",
                filter: "[DispatchedUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_Failed",
                table: "Jobs",
                columns: new[] { "WorkspaceId", "CompletedUtc" },
                filter: "[Status] = 3");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxMessages_Undelivered",
                table: "OutboxMessages");

            migrationBuilder.DropIndex(
                name: "IX_Jobs_Failed",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "Jobs");
        }
    }
}
