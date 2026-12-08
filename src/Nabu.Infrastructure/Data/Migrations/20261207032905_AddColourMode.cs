using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddColourMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR 0030: people who already have an account keep the light look they know (ColourMode.Light = 1); new
            // accounts follow their device (System = 0, the entity's default).
            migrationBuilder.AddColumn<int>(
                name: "ColourMode",
                table: "AspNetUsers",
                type: "int",
                nullable: false,
                defaultValue: 1);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ColourMode",
                table: "AspNetUsers");
        }
    }
}
