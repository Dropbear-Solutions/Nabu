using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nabu.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class RecordingApiV11 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ClientId",
                table: "Recordings",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Source",
                table: "Recordings",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "ClientId",
                table: "RecordingEvents",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ImageReceivedBytes",
                table: "RecordingEvents",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ImageUploadBytes",
                table: "RecordingEvents",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Recordings_UserId_ClientId",
                table: "Recordings",
                columns: new[] { "UserId", "ClientId" },
                unique: true,
                filter: "[ClientId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RecordingEvents_RecordingId_ClientId",
                table: "RecordingEvents",
                columns: new[] { "RecordingId", "ClientId" },
                unique: true,
                filter: "[ClientId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Recordings_UserId_ClientId",
                table: "Recordings");

            migrationBuilder.DropIndex(
                name: "IX_RecordingEvents_RecordingId_ClientId",
                table: "RecordingEvents");

            migrationBuilder.DropColumn(
                name: "ClientId",
                table: "Recordings");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "Recordings");

            migrationBuilder.DropColumn(
                name: "ClientId",
                table: "RecordingEvents");

            migrationBuilder.DropColumn(
                name: "ImageReceivedBytes",
                table: "RecordingEvents");

            migrationBuilder.DropColumn(
                name: "ImageUploadBytes",
                table: "RecordingEvents");
        }
    }
}
