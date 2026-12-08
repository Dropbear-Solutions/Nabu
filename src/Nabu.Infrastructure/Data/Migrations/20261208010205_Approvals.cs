using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class Approvals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PublishedUtc",
                table: "Guides",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PublishedVersionNumber",
                table: "Guides",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "GuideReviews",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GuideId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionNumber = table.Column<int>(type: "int", nullable: false),
                    RequestedById = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RequestedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RequiredApprovals = table.Column<int>(type: "int", nullable: false),
                    Message = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    State = table.Column<int>(type: "int", nullable: false),
                    ClosedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ClosedById = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuideReviews", x => x.Id);
                    table.CheckConstraint("CK_GuideReviews_RequiredApprovals", "[RequiredApprovals] >= 1");
                    table.ForeignKey(
                        name: "FK_GuideReviews_AspNetUsers_RequestedById",
                        column: x => x.RequestedById,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_GuideReviews_Guides_GuideId",
                        column: x => x.GuideId,
                        principalTable: "Guides",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GuideReviewers",
                columns: table => new
                {
                    ReviewId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Decision = table.Column<int>(type: "int", nullable: true),
                    DecidedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Comment = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuideReviewers", x => new { x.ReviewId, x.UserId });
                    table.ForeignKey(
                        name: "FK_GuideReviewers_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_GuideReviewers_GuideReviews_ReviewId",
                        column: x => x.ReviewId,
                        principalTable: "GuideReviews",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GuideReviewers_UserId_Decision",
                table: "GuideReviewers",
                columns: new[] { "UserId", "Decision" });

            migrationBuilder.CreateIndex(
                name: "IX_GuideReviews_GuideId_RequestedUtc",
                table: "GuideReviews",
                columns: new[] { "GuideId", "RequestedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_GuideReviews_Open",
                table: "GuideReviews",
                column: "GuideId",
                unique: true,
                filter: "[State] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_GuideReviews_RequestedById",
                table: "GuideReviews",
                column: "RequestedById");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GuideReviewers");

            migrationBuilder.DropTable(
                name: "GuideReviews");

            migrationBuilder.DropColumn(
                name: "PublishedUtc",
                table: "Guides");

            migrationBuilder.DropColumn(
                name: "PublishedVersionNumber",
                table: "Guides");
        }
    }
}
