using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFoldersGrantsAndTeams : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR 0025: v0.1's GuideShares table is copied into Grants below and no longer used. It is kept, untouched,
            // for one release so that an upgrade can be checked against it, and dropped by a later migration.
            migrationBuilder.AddColumn<Guid>(
                name: "FolderId",
                table: "Guides",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Folders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ParentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Path = table.Column<string>(type: "varchar(331)", unicode: false, maxLength: 331, nullable: false),
                    BoundaryPath = table.Column<string>(type: "varchar(331)", unicode: false, maxLength: 331, nullable: true),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    IsRestricted = table.Column<bool>(type: "bit", nullable: false),
                    RequiredApprovals = table.Column<int>(type: "int", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DeletedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Folders", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Folders_AspNetUsers_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Folders_AspNetUsers_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Folders_Folders_ParentId",
                        column: x => x.ParentId,
                        principalTable: "Folders",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Folders_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Grants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ItemType = table.Column<int>(type: "int", nullable: false),
                    ItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PrincipalType = table.Column<int>(type: "int", nullable: false),
                    PrincipalId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Level = table.Column<int>(type: "int", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Grants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Grants_AspNetUsers_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Grants_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Teams",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Teams", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Teams_AspNetUsers_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Teams_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TeamMembers",
                columns: table => new
                {
                    TeamId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AddedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TeamMembers", x => new { x.TeamId, x.UserId });
                    table.ForeignKey(
                        name: "FK_TeamMembers_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_TeamMembers_Teams_TeamId",
                        column: x => x.TeamId,
                        principalTable: "Teams",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // ADR 0025: nobody may see more or less after the upgrade than before. In v0.1 a guide was private to its
            // owner unless shared, so each guide moves into its owner's personal space (Restricted, managed by them),
            // and each share becomes a grant of the same level on the guide (View stays View, Edit stays Edit).
            migrationBuilder.Sql(
                """
                INSERT INTO [Folders] ([Id], [WorkspaceId], [ParentId], [Name], [Path], [BoundaryPath], [Kind], [OwnerUserId], [IsRestricted], [RequiredApprovals], [CreatedUtc], [CreatedByUserId])
                SELECT NEWID(), o.[WorkspaceId], NULL, N'Personal', '', NULL, 1, o.[OwnerId], 1, 0, SYSUTCDATETIME(), o.[OwnerId]
                FROM (SELECT DISTINCT [WorkspaceId], [OwnerId] FROM [Guides]) AS o;
                """);
            migrationBuilder.Sql(
                """
                UPDATE [Folders]
                SET [Path] = '/' + LOWER(REPLACE(CONVERT(varchar(36), [Id]), '-', '')) + '/'
                WHERE [Path] = '';
                UPDATE [Folders] SET [BoundaryPath] = [Path] WHERE [Kind] = 1;
                """);
            migrationBuilder.Sql(
                """
                INSERT INTO [Grants] ([Id], [WorkspaceId], [ItemType], [ItemId], [PrincipalType], [PrincipalId], [Level], [CreatedByUserId], [CreatedUtc])
                SELECT NEWID(), f.[WorkspaceId], 0, f.[Id], 0, f.[OwnerUserId], 4, f.[OwnerUserId], SYSUTCDATETIME()
                FROM [Folders] f
                WHERE f.[Kind] = 1;
                """);
            migrationBuilder.Sql(
                """
                UPDATE g SET g.[FolderId] = f.[Id]
                FROM [Guides] g
                JOIN [Folders] f ON f.[Kind] = 1 AND f.[WorkspaceId] = g.[WorkspaceId] AND f.[OwnerUserId] = g.[OwnerId];
                """);
            migrationBuilder.Sql(
                """
                INSERT INTO [Grants] ([Id], [WorkspaceId], [ItemType], [ItemId], [PrincipalType], [PrincipalId], [Level], [CreatedByUserId], [CreatedUtc])
                SELECT NEWID(), g.[WorkspaceId], 1, s.[GuideId], 0, s.[UserId], CASE s.[Permission] WHEN 2 THEN 3 ELSE 1 END, s.[CreatedByUserId], s.[CreatedUtc]
                FROM [GuideShares] s
                JOIN [Guides] g ON g.[Id] = s.[GuideId];
                """);

            migrationBuilder.AlterColumn<Guid>(
                name: "FolderId",
                table: "Guides",
                type: "uniqueidentifier",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Guides_FolderId",
                table: "Guides",
                column: "FolderId");

            migrationBuilder.CreateIndex(
                name: "IX_Folders_CreatedByUserId",
                table: "Folders",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Folders_OwnerUserId",
                table: "Folders",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Folders_ParentId",
                table: "Folders",
                column: "ParentId");

            migrationBuilder.CreateIndex(
                name: "IX_Folders_WorkspaceId_OwnerUserId",
                table: "Folders",
                columns: new[] { "WorkspaceId", "OwnerUserId" },
                unique: true,
                filter: "[Kind] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Folders_WorkspaceId_ParentId",
                table: "Folders",
                columns: new[] { "WorkspaceId", "ParentId" });

            migrationBuilder.CreateIndex(
                name: "IX_Folders_WorkspaceId_Path",
                table: "Folders",
                columns: new[] { "WorkspaceId", "Path" });

            migrationBuilder.CreateIndex(
                name: "IX_Grants_CreatedByUserId",
                table: "Grants",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Grants_ItemType_ItemId_PrincipalType_PrincipalId",
                table: "Grants",
                columns: new[] { "ItemType", "ItemId", "PrincipalType", "PrincipalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Grants_PrincipalType_PrincipalId_ItemType_ItemId",
                table: "Grants",
                columns: new[] { "PrincipalType", "PrincipalId", "ItemType", "ItemId" })
                .Annotation("SqlServer:Include", new[] { "Level" });

            migrationBuilder.CreateIndex(
                name: "IX_Grants_WorkspaceId",
                table: "Grants",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_TeamMembers_UserId",
                table: "TeamMembers",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Teams_CreatedByUserId",
                table: "Teams",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Teams_WorkspaceId_Name",
                table: "Teams",
                columns: new[] { "WorkspaceId", "Name" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Guides_Folders_FolderId",
                table: "Guides",
                column: "FolderId",
                principalTable: "Folders",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Guides_Folders_FolderId",
                table: "Guides");

            migrationBuilder.DropTable(
                name: "Folders");

            migrationBuilder.DropTable(
                name: "Grants");

            migrationBuilder.DropTable(
                name: "TeamMembers");

            migrationBuilder.DropTable(
                name: "Teams");

            migrationBuilder.DropIndex(
                name: "IX_Guides_FolderId",
                table: "Guides");

            migrationBuilder.DropColumn(
                name: "FolderId",
                table: "Guides");
        }
    }
}
