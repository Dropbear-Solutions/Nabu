using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class RedactionPipeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // PRV-03, PRV-05 and PRV-07 (ADRs 0042, 0043). Every existing workspace keeps its originals, for its Owners
            // and Admins (0), with the default detectors and seven days of review; no image is flattened. New, empty
            // RedactionRules table.
            migrationBuilder.AddColumn<int>(
                name: "OriginalsPolicy",
                table: "Workspaces",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RedactionReviewDays",
                table: "Workspaces",
                type: "int",
                nullable: false,
                defaultValue: 7);

            migrationBuilder.AddColumn<string>(
                name: "RedactionSettingsJson",
                table: "Workspaces",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FlattenDueUtc",
                table: "Steps",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ImageFlattenedUtc",
                table: "Steps",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RedactionRules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Value = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Enabled = table.Column<bool>(type: "bit", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedById = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RedactionRules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RedactionRules_AspNetUsers_CreatedById",
                        column: x => x.CreatedById,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_RedactionRules_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Steps_FlattenDueUtc",
                table: "Steps",
                column: "FlattenDueUtc",
                filter: "[FlattenDueUtc] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RedactionRules_CreatedById",
                table: "RedactionRules",
                column: "CreatedById");

            migrationBuilder.CreateIndex(
                name: "IX_RedactionRules_WorkspaceId_Kind",
                table: "RedactionRules",
                columns: new[] { "WorkspaceId", "Kind" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RedactionRules");

            migrationBuilder.DropIndex(
                name: "IX_Steps_FlattenDueUtc",
                table: "Steps");

            migrationBuilder.DropColumn(
                name: "OriginalsPolicy",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "RedactionReviewDays",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "RedactionSettingsJson",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "FlattenDueUtc",
                table: "Steps");

            migrationBuilder.DropColumn(
                name: "ImageFlattenedUtc",
                table: "Steps");
        }
    }
}
