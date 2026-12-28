using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yunji.Data.Migrations
{
    /// <inheritdoc />
    public partial class KeyRotation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "rotation_in_progress",
                table: "orgs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "rotation_started_at",
                table: "orgs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "enc_pk",
                table: "accounts",
                type: "bytea",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "rotation_in_progress",
                table: "orgs");

            migrationBuilder.DropColumn(
                name: "rotation_started_at",
                table: "orgs");

            migrationBuilder.DropColumn(
                name: "enc_pk",
                table: "accounts");
        }
    }
}
