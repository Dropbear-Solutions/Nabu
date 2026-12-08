using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class Callouts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CalloutStyle",
                table: "Steps",
                type: "int",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Steps_CalloutStyle",
                table: "Steps",
                sql: "([Kind] = 2 AND [CalloutStyle] IS NOT NULL) OR ([Kind] <> 2 AND [CalloutStyle] IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Steps_CalloutStyle",
                table: "Steps");

            migrationBuilder.DropColumn(
                name: "CalloutStyle",
                table: "Steps");
        }
    }
}
