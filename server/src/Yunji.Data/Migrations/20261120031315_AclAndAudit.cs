using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yunji.Data.Migrations
{
    /// <inheritdoc />
    public partial class AclAndAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "create_policy",
                table: "orgs",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "everyone");

            migrationBuilder.AddColumn<string>(
                name: "scope",
                table: "items",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "org");

            migrationBuilder.CreateTable(
                name: "item_acl",
                columns: table => new
                {
                    org_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    item_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    principal_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    principal_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    can_edit = table.Column<bool>(type: "boolean", nullable: false),
                    can_delete = table.Column<bool>(type: "boolean", nullable: false),
                    can_add = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_item_acl", x => new { x.org_id, x.item_id, x.principal_type, x.principal_id });
                });

            migrationBuilder.CreateTable(
                name: "item_audit",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    org_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    item_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    actor_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    device_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ciphertext = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_item_audit", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_item_audit_org_id_item_id_created_at",
                table: "item_audit",
                columns: new[] { "org_id", "item_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "item_acl");

            migrationBuilder.DropTable(
                name: "item_audit");

            migrationBuilder.DropColumn(
                name: "create_policy",
                table: "orgs");

            migrationBuilder.DropColumn(
                name: "scope",
                table: "items");
        }
    }
}
