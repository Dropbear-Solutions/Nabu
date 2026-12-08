using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class Pages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Pages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FolderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DeletedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    TrashEntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Pages", x => x.Id);
                    table.CheckConstraint("CK_Pages_TrashEntry", "([DeletedUtc] IS NULL AND [TrashEntryId] IS NULL) OR ([DeletedUtc] IS NOT NULL AND [TrashEntryId] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_Pages_AspNetUsers_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Pages_Folders_FolderId",
                        column: x => x.FolderId,
                        principalTable: "Folders",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Pages_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PageBlocks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    Html = table.Column<string>(type: "nvarchar(max)", maxLength: 40000, nullable: false),
                    Text = table.Column<string>(type: "nvarchar(max)", maxLength: 20000, nullable: false),
                    Level = table.Column<int>(type: "int", nullable: true),
                    GuideId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    VideoProvider = table.Column<int>(type: "int", nullable: true),
                    VideoId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    FileKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    FileName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    ContentType = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    FileSize = table.Column<long>(type: "bigint", nullable: true),
                    Width = table.Column<int>(type: "int", nullable: true),
                    Height = table.Column<int>(type: "int", nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PageBlocks", x => x.Id);
                    table.CheckConstraint("CK_PageBlocks_Guide", "([Kind] = 2 AND [GuideId] IS NOT NULL) OR ([Kind] <> 2 AND [GuideId] IS NULL)");
                    table.CheckConstraint("CK_PageBlocks_Level", "[Level] IS NULL OR [Level] IN (2, 3)");
                    table.ForeignKey(
                        name: "FK_PageBlocks_Pages_PageId",
                        column: x => x.PageId,
                        principalTable: "Pages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PageBlocks_FileKey",
                table: "PageBlocks",
                column: "FileKey",
                filter: "[FileKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PageBlocks_GuideId",
                table: "PageBlocks",
                column: "GuideId",
                filter: "[GuideId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PageBlocks_PageId_SortOrder",
                table: "PageBlocks",
                columns: new[] { "PageId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_Pages_FolderId",
                table: "Pages",
                column: "FolderId");

            migrationBuilder.CreateIndex(
                name: "IX_Pages_OwnerId",
                table: "Pages",
                column: "OwnerId");

            migrationBuilder.CreateIndex(
                name: "IX_Pages_TrashEntryId",
                table: "Pages",
                column: "TrashEntryId",
                filter: "[TrashEntryId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Pages_WorkspaceId_UpdatedUtc",
                table: "Pages",
                columns: new[] { "WorkspaceId", "UpdatedUtc" },
                filter: "[DeletedUtc] IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PageBlocks");

            migrationBuilder.DropTable(
                name: "Pages");
        }
    }
}
