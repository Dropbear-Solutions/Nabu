using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class PageVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PublishedUtc",
                table: "Pages",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PublishedVersionNumber",
                table: "Pages",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Status",
                table: "Pages",
                type: "int",
                nullable: false,
                defaultValue: 0);

            // ADR 0074: pages made before they had a status were read by everyone as they were: they are Published.
            migrationBuilder.Sql("UPDATE [Pages] SET [Status] = 1;");

            migrationBuilder.CreateTable(
                name: "PageSnapshotSchedules",
                columns: table => new
                {
                    PageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DueUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastEditorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PageSnapshotSchedules", x => x.PageId);
                    table.ForeignKey(
                        name: "FK_PageSnapshotSchedules_Pages_PageId",
                        column: x => x.PageId,
                        principalTable: "Pages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PageVersions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    AuthorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    BlockCount = table.Column<int>(type: "int", nullable: false),
                    Snapshot = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    ContentHash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    RestoredNumber = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PageVersions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PageVersions_AspNetUsers_AuthorId",
                        column: x => x.AuthorId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PageVersions_Pages_PageId",
                        column: x => x.PageId,
                        principalTable: "Pages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PageVersionFiles",
                columns: table => new
                {
                    VersionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FileKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    PageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PageVersionFiles", x => new { x.VersionId, x.FileKey });
                    table.ForeignKey(
                        name: "FK_PageVersionFiles_PageVersions_VersionId",
                        column: x => x.VersionId,
                        principalTable: "PageVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PageVersionFiles_FileKey",
                table: "PageVersionFiles",
                column: "FileKey");

            migrationBuilder.CreateIndex(
                name: "IX_PageVersionFiles_PageId",
                table: "PageVersionFiles",
                column: "PageId");

            migrationBuilder.CreateIndex(
                name: "IX_PageVersions_AuthorId",
                table: "PageVersions",
                column: "AuthorId");

            migrationBuilder.CreateIndex(
                name: "IX_PageVersions_PageId_Number",
                table: "PageVersions",
                columns: new[] { "PageId", "Number" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PageSnapshotSchedules");

            migrationBuilder.DropTable(
                name: "PageVersionFiles");

            migrationBuilder.DropTable(
                name: "PageVersions");

            migrationBuilder.DropColumn(
                name: "PublishedUtc",
                table: "Pages");

            migrationBuilder.DropColumn(
                name: "PublishedVersionNumber",
                table: "Pages");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "Pages");
        }
    }
}
