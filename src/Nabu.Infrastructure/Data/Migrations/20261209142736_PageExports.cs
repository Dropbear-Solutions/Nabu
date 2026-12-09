using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class PageExports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "GuideId",
                table: "ExportFiles",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AddColumn<Guid>(
                name: "PageId",
                table: "ExportFiles",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExportFiles_PageId",
                table: "ExportFiles",
                column: "PageId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ExportFiles_Item",
                table: "ExportFiles",
                sql: "([GuideId] IS NOT NULL AND [PageId] IS NULL) OR ([GuideId] IS NULL AND [PageId] IS NOT NULL)");

            migrationBuilder.AddForeignKey(
                name: "FK_ExportFiles_Pages_PageId",
                table: "ExportFiles",
                column: "PageId",
                principalTable: "Pages",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ExportFiles_Pages_PageId",
                table: "ExportFiles");

            migrationBuilder.DropIndex(
                name: "IX_ExportFiles_PageId",
                table: "ExportFiles");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ExportFiles_Item",
                table: "ExportFiles");

            migrationBuilder.DropColumn(
                name: "PageId",
                table: "ExportFiles");

            migrationBuilder.AlterColumn<Guid>(
                name: "GuideId",
                table: "ExportFiles",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);
        }
    }
}
