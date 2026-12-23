using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class HoneyTraps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AccessBlocks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Network = table.Column<string>(type: "varchar(50)", unicode: false, maxLength: 50, nullable: true),
                    Trap = table.Column<byte>(type: "tinyint", nullable: false),
                    IncidentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CloudflareUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccessBlocks", x => x.Id);
                    table.CheckConstraint("CK_AccessBlocks_UserOrNetwork", "([UserId] IS NULL AND [Network] IS NOT NULL) OR ([UserId] IS NOT NULL AND [Network] IS NULL)");
                    table.ForeignKey(
                        name: "FK_AccessBlocks_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "HoneyTrapIncidents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OccurredUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Trap = table.Column<byte>(type: "tinyint", nullable: false),
                    What = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Method = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ClientIp = table.Column<string>(type: "varchar(45)", unicode: false, maxLength: 45, nullable: true),
                    UserAgent = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Referrer = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Country = table.Column<string>(type: "nvarchar(2)", maxLength: 2, nullable: true),
                    RayId = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    UserBlocked = table.Column<bool>(type: "bit", nullable: false),
                    AddressBlocked = table.Column<bool>(type: "bit", nullable: false),
                    Restraint = table.Column<byte>(type: "tinyint", nullable: false),
                    Alert = table.Column<byte>(type: "tinyint", nullable: false),
                    AlertedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HoneyTrapIncidents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_HoneyTrapIncidents_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccessBlocks_CreatedUtc",
                table: "AccessBlocks",
                column: "CreatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_AccessBlocks_Network",
                table: "AccessBlocks",
                column: "Network",
                unique: true,
                filter: "[Network] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AccessBlocks_UserId",
                table: "AccessBlocks",
                column: "UserId",
                unique: true,
                filter: "[UserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_HoneyTrapIncidents_Alert_AlertedUtc",
                table: "HoneyTrapIncidents",
                columns: new[] { "Alert", "AlertedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_HoneyTrapIncidents_OccurredUtc",
                table: "HoneyTrapIncidents",
                column: "OccurredUtc");

            migrationBuilder.CreateIndex(
                name: "IX_HoneyTrapIncidents_UserId",
                table: "HoneyTrapIncidents",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccessBlocks");

            migrationBuilder.DropTable(
                name: "HoneyTrapIncidents");
        }
    }
}
