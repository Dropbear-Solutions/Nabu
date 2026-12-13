using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <summary>
    /// ANL-01 (ADR 0080): readings come through the outbox; each keeps its message's ID, unique where there is one, so a
    /// message delivered twice is counted once. Readings from before have none.
    /// </summary>
    public partial class ViewEventId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "EventId",
                table: "PageViews",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "EventId",
                table: "GuideViews",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PageViews_EventId",
                table: "PageViews",
                column: "EventId",
                unique: true,
                filter: "[EventId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_GuideViews_EventId",
                table: "GuideViews",
                column: "EventId",
                unique: true,
                filter: "[EventId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PageViews_EventId",
                table: "PageViews");

            migrationBuilder.DropIndex(
                name: "IX_GuideViews_EventId",
                table: "GuideViews");

            migrationBuilder.DropColumn(
                name: "EventId",
                table: "PageViews");

            migrationBuilder.DropColumn(
                name: "EventId",
                table: "GuideViews");
        }
    }
}
