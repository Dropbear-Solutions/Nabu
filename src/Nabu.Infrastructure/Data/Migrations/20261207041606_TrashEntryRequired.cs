using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class TrashEntryRequired : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // LIB-08 (ADR 0031): an item is in the trash exactly when it carries its trash entry. LibraryItemsAndTrash
            // gave every guide deleted before the upgrade its entry, and no folder was deleted before this release, so
            // every existing row already passes.
            migrationBuilder.AddCheckConstraint(
                name: "CK_Guides_TrashEntry",
                table: "Guides",
                sql: "([DeletedUtc] IS NULL AND [TrashEntryId] IS NULL) OR ([DeletedUtc] IS NOT NULL AND [TrashEntryId] IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Folders_TrashEntry",
                table: "Folders",
                sql: "([DeletedUtc] IS NULL AND [TrashEntryId] IS NULL) OR ([DeletedUtc] IS NOT NULL AND [TrashEntryId] IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Guides_TrashEntry",
                table: "Guides");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Folders_TrashEntry",
                table: "Folders");
        }
    }
}
