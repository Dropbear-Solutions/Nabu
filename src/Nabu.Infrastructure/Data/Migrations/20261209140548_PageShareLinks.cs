using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class PageShareLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ShareLinks_GuideId_Active",
                table: "ShareLinks");

            migrationBuilder.AlterColumn<Guid>(
                name: "GuideId",
                table: "ShareLinks",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AddColumn<Guid>(
                name: "PageId",
                table: "ShareLinks",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShareLinks_GuideId_Active",
                table: "ShareLinks",
                column: "GuideId",
                unique: true,
                filter: "[RevokedUtc] IS NULL AND [GuideId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ShareLinks_PageId",
                table: "ShareLinks",
                column: "PageId");

            migrationBuilder.CreateIndex(
                name: "IX_ShareLinks_PageId_Active",
                table: "ShareLinks",
                column: "PageId",
                unique: true,
                filter: "[RevokedUtc] IS NULL AND [PageId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ShareLinks_Item",
                table: "ShareLinks",
                sql: "([GuideId] IS NOT NULL AND [PageId] IS NULL) OR ([GuideId] IS NULL AND [PageId] IS NOT NULL)");

            migrationBuilder.AddForeignKey(
                name: "FK_ShareLinks_Pages_PageId",
                table: "ShareLinks",
                column: "PageId",
                principalTable: "Pages",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ShareLinks_Pages_PageId",
                table: "ShareLinks");

            migrationBuilder.DropIndex(
                name: "IX_ShareLinks_GuideId_Active",
                table: "ShareLinks");

            migrationBuilder.DropIndex(
                name: "IX_ShareLinks_PageId",
                table: "ShareLinks");

            migrationBuilder.DropIndex(
                name: "IX_ShareLinks_PageId_Active",
                table: "ShareLinks");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ShareLinks_Item",
                table: "ShareLinks");

            migrationBuilder.DropColumn(
                name: "PageId",
                table: "ShareLinks");

            migrationBuilder.AlterColumn<Guid>(
                name: "GuideId",
                table: "ShareLinks",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShareLinks_GuideId_Active",
                table: "ShareLinks",
                column: "GuideId",
                unique: true,
                filter: "[RevokedUtc] IS NULL");
        }
    }
}
