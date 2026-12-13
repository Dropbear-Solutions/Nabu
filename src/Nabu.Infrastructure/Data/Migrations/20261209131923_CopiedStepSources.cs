using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <summary>
    /// EDT-11 (ADR 0077): a row copied from another guide remembers the guide and the row it came from. Existing rows
    /// get null: where they came from was not kept. No foreign key: the copy outlives its source.
    /// </summary>
    public partial class CopiedStepSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SourceGuideId",
                table: "Steps",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceStepId",
                table: "Steps",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Steps_Source",
                table: "Steps",
                sql: "([SourceGuideId] IS NULL AND [SourceStepId] IS NULL) OR ([SourceGuideId] IS NOT NULL AND [SourceStepId] IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Steps_Source",
                table: "Steps");

            migrationBuilder.DropColumn(
                name: "SourceGuideId",
                table: "Steps");

            migrationBuilder.DropColumn(
                name: "SourceStepId",
                table: "Steps");
        }
    }
}
