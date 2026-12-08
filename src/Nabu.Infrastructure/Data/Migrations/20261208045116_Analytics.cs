using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class Analytics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "AnalyticsMode",
                table: "Workspaces",
                type: "tinyint",
                nullable: false,
                defaultValue: (byte)0);

            migrationBuilder.CreateTable(
                name: "AnalyticsSalts",
                columns: table => new
                {
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Salt = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnalyticsSalts", x => x.Day);
                });

            migrationBuilder.CreateTable(
                name: "GuideViewDays",
                columns: table => new
                {
                    GuideId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Views = table.Column<int>(type: "int", nullable: false),
                    Visitors = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuideViewDays", x => new { x.GuideId, x.Day });
                    table.ForeignKey(
                        name: "FK_GuideViewDays_Guides_GuideId",
                        column: x => x.GuideId,
                        principalTable: "Guides",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GuideViews",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GuideId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ViewedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    VisitorHash = table.Column<byte[]>(type: "binary(16)", fixedLength: true, maxLength: 16, nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Source = table.Column<byte>(type: "tinyint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuideViews", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GuideViews_Guides_GuideId",
                        column: x => x.GuideId,
                        principalTable: "Guides",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GuideViewTotals",
                columns: table => new
                {
                    GuideId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Views = table.Column<long>(type: "bigint", nullable: false),
                    LastViewedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuideViewTotals", x => x.GuideId);
                    table.ForeignKey(
                        name: "FK_GuideViewTotals_Guides_GuideId",
                        column: x => x.GuideId,
                        principalTable: "Guides",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GuideViewDays_WorkspaceId_Day",
                table: "GuideViewDays",
                columns: new[] { "WorkspaceId", "Day" })
                .Annotation("SqlServer:Include", new[] { "Views", "Visitors" });

            migrationBuilder.CreateIndex(
                name: "IX_GuideViews_GuideId_VisitorHash_ViewedUtc",
                table: "GuideViews",
                columns: new[] { "GuideId", "VisitorHash", "ViewedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_GuideViews_UserId",
                table: "GuideViews",
                column: "UserId",
                filter: "[UserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_GuideViews_ViewedUtc",
                table: "GuideViews",
                column: "ViewedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_GuideViews_WorkspaceId_ViewedUtc",
                table: "GuideViews",
                columns: new[] { "WorkspaceId", "ViewedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_GuideViewTotals_WorkspaceId",
                table: "GuideViewTotals",
                column: "WorkspaceId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AnalyticsSalts");

            migrationBuilder.DropTable(
                name: "GuideViewDays");

            migrationBuilder.DropTable(
                name: "GuideViews");

            migrationBuilder.DropTable(
                name: "GuideViewTotals");

            migrationBuilder.DropColumn(
                name: "AnalyticsMode",
                table: "Workspaces");
        }
    }
}
