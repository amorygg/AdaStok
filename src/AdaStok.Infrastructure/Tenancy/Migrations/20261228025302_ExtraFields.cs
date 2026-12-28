using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class ExtraFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "extras",
                schema: "adastok",
                table: "skus",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'{}'::jsonb");

            migrationBuilder.CreateTable(
                name: "field_definitions",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    name_id = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    name_en = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    required = table.Column<bool>(type: "boolean", nullable: false),
                    choices = table.Column<string[]>(type: "text[]", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_field_definitions", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("choices_for_choice", "(type = 'choice') = (cardinality(choices) > 0)");
                    table.CheckConstraint("has_a_name", "coalesce(name_id, name_en) <> ''");
                    table.CheckConstraint("key_format", "key ~ '^[a-z0-9_]{1,40}$'");
                    table.ForeignKey(
                        name: "FK_field_definitions_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "extras_are_named",
                schema: "adastok",
                table: "skus",
                sql: "jsonb_typeof(extras) = 'object'");

            migrationBuilder.CreateIndex(
                name: "IX_field_definitions_tenant_id_key",
                schema: "adastok",
                table: "field_definitions",
                columns: new[] { "tenant_id", "key" },
                unique: true);

            migrationBuilder.ProtectTenantTable("field_definitions", "name_id", "name_en", "required", "choices", "active");
            migrationBuilder.Sql("GRANT UPDATE (extras) ON adastok.skus TO adastok_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "field_definitions",
                schema: "adastok");

            migrationBuilder.DropCheckConstraint(
                name: "extras_are_named",
                schema: "adastok",
                table: "skus");

            migrationBuilder.DropColumn(
                name: "extras",
                schema: "adastok",
                table: "skus");
        }
    }
}
