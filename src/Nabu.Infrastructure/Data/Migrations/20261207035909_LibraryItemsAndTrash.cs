using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class LibraryItemsAndTrash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // GEN-05: workspaces that already exist keep making guides as before (no automatic crop) until an admin turns
            // it on; new workspaces have it on (the entity's default).
            migrationBuilder.AddColumn<bool>(
                name: "AutoZoom",
                table: "Workspaces",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "TrashRetentionDays",
                table: "Workspaces",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Kind",
                table: "Steps",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "TrashEntryId",
                table: "Guides",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TrashEntryId",
                table: "Folders",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Favourites",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ItemType = table.Column<int>(type: "int", nullable: false),
                    ItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Favourites", x => new { x.UserId, x.ItemType, x.ItemId });
                    table.ForeignKey(
                        name: "FK_Favourites_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Tags",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    NormalizedName = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Tags", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Tags_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TrashEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ItemType = table.Column<int>(type: "int", nullable: false),
                    ItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DeletedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DeletedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrashEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TrashEntries_AspNetUsers_DeletedByUserId",
                        column: x => x.DeletedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_TrashEntries_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ItemTags",
                columns: table => new
                {
                    TagId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ItemType = table.Column<int>(type: "int", nullable: false),
                    ItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ItemTags", x => new { x.TagId, x.ItemType, x.ItemId });
                    table.ForeignKey(
                        name: "FK_ItemTags_Tags_TagId",
                        column: x => x.TagId,
                        principalTable: "Tags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // LIB-08 (ADR 0031): guides deleted before the upgrade were hidden until their purge; now they are in the trash,
            // each as its own entry, and can be restored until their retention ends. Who deleted them was not recorded.
            migrationBuilder.Sql(
                """
                INSERT INTO [TrashEntries] ([Id], [WorkspaceId], [ItemType], [ItemId], [DeletedUtc], [DeletedByUserId])
                SELECT NEWID(), [WorkspaceId], 1, [Id], [DeletedUtc], NULL FROM [Guides] WHERE [DeletedUtc] IS NOT NULL;

                UPDATE g SET g.[TrashEntryId] = t.[Id]
                FROM [Guides] AS g
                JOIN [TrashEntries] AS t ON t.[ItemType] = 1 AND t.[ItemId] = g.[Id];
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Guides_TrashEntryId",
                table: "Guides",
                column: "TrashEntryId",
                filter: "[TrashEntryId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Guides_WorkspaceId_CreatedUtc",
                table: "Guides",
                columns: new[] { "WorkspaceId", "CreatedUtc" },
                filter: "[DeletedUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Guides_WorkspaceId_Title",
                table: "Guides",
                columns: new[] { "WorkspaceId", "Title" },
                filter: "[DeletedUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Folders_TrashEntryId",
                table: "Folders",
                column: "TrashEntryId",
                filter: "[TrashEntryId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Favourites_ItemType_ItemId",
                table: "Favourites",
                columns: new[] { "ItemType", "ItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_ItemTags_ItemType_ItemId",
                table: "ItemTags",
                columns: new[] { "ItemType", "ItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_Tags_WorkspaceId_NormalizedName",
                table: "Tags",
                columns: new[] { "WorkspaceId", "NormalizedName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TrashEntries_DeletedByUserId",
                table: "TrashEntries",
                column: "DeletedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_TrashEntries_DeletedUtc",
                table: "TrashEntries",
                column: "DeletedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_TrashEntries_ItemType_ItemId",
                table: "TrashEntries",
                columns: new[] { "ItemType", "ItemId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TrashEntries_WorkspaceId_DeletedUtc",
                table: "TrashEntries",
                columns: new[] { "WorkspaceId", "DeletedUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Favourites");

            migrationBuilder.DropTable(
                name: "ItemTags");

            migrationBuilder.DropTable(
                name: "TrashEntries");

            migrationBuilder.DropTable(
                name: "Tags");

            migrationBuilder.DropIndex(
                name: "IX_Guides_TrashEntryId",
                table: "Guides");

            migrationBuilder.DropIndex(
                name: "IX_Guides_WorkspaceId_CreatedUtc",
                table: "Guides");

            migrationBuilder.DropIndex(
                name: "IX_Guides_WorkspaceId_Title",
                table: "Guides");

            migrationBuilder.DropIndex(
                name: "IX_Folders_TrashEntryId",
                table: "Folders");

            migrationBuilder.DropColumn(
                name: "AutoZoom",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "TrashRetentionDays",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "Steps");

            migrationBuilder.DropColumn(
                name: "TrashEntryId",
                table: "Guides");

            migrationBuilder.DropColumn(
                name: "TrashEntryId",
                table: "Folders");
        }
    }
}
