using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class ContentAddressedImages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR 0028: renditions are a cache of what the originals and their layers show, so nothing is copied. They are
            // rebuilt in the background (RekeyStepImagesJob queues RenderStepImagesJob for every guide it moves) or on first
            // view, and the storage clean-up deletes the old files under guides/ once nothing refers to them.
            migrationBuilder.DropTable(
                name: "StepRenditions");

            migrationBuilder.AddColumn<byte[]>(
                name: "ImageSourceHash",
                table: "Steps",
                type: "binary(32)",
                fixedLength: true,
                maxLength: 32,
                nullable: true,
                computedColumnSql: "CASE WHEN [ImageBlobKey] IS NULL THEN NULL ELSE CAST(HASHBYTES('SHA2_256', [ImageBlobKey] + NCHAR(10) + ISNULL([ViewJson], N'')) AS binary(32)) END",
                stored: true);

            migrationBuilder.CreateTable(
                name: "Blobs",
                columns: table => new
                {
                    Key = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Length = table.Column<long>(type: "bigint", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    OrphanedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Blobs", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "ImageRenditions",
                columns: table => new
                {
                    SourceHash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    RendererVersion = table.Column<int>(type: "int", nullable: false),
                    Size = table.Column<int>(type: "int", nullable: false),
                    BlobKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Width = table.Column<int>(type: "int", nullable: false),
                    Height = table.Column<int>(type: "int", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    OrphanedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImageRenditions", x => new { x.SourceHash, x.RendererVersion, x.Size });
                });

            migrationBuilder.CreateIndex(
                name: "IX_Steps_ImageBlobKey",
                table: "Steps",
                column: "ImageBlobKey",
                filter: "[ImageBlobKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Steps_ImageSourceHash",
                table: "Steps",
                column: "ImageSourceHash");

            migrationBuilder.CreateIndex(
                name: "IX_Blobs_OrphanedUtc",
                table: "Blobs",
                column: "OrphanedUtc",
                filter: "[OrphanedUtc] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ImageRenditions_BlobKey",
                table: "ImageRenditions",
                column: "BlobKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Blobs");

            migrationBuilder.DropTable(
                name: "ImageRenditions");

            migrationBuilder.DropIndex(
                name: "IX_Steps_ImageBlobKey",
                table: "Steps");

            migrationBuilder.DropIndex(
                name: "IX_Steps_ImageSourceHash",
                table: "Steps");

            migrationBuilder.DropColumn(
                name: "ImageSourceHash",
                table: "Steps");

            migrationBuilder.CreateTable(
                name: "StepRenditions",
                columns: table => new
                {
                    StepId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    BlobKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Height = table.Column<int>(type: "int", nullable: false),
                    SourceHash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    Width = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StepRenditions", x => new { x.StepId, x.Kind });
                    table.ForeignKey(
                        name: "FK_StepRenditions_Steps_StepId",
                        column: x => x.StepId,
                        principalTable: "Steps",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StepRenditions_BlobKey",
                table: "StepRenditions",
                column: "BlobKey",
                unique: true);
        }
    }
}
