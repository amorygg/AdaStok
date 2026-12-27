using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class Catalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "products",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    category = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    axes = table.Column<string[]>(type: "text[]", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_products", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_products_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "skus",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    code_key = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    base_unit = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    scale = table.Column<int>(type: "integer", nullable: false),
                    options = table.Column<string>(type: "jsonb", nullable: false),
                    option_key = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_skus", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("code_clean", "code = btrim(code) AND code <> '' AND code_key = upper(code)");
                    table.CheckConstraint("scale_range", "scale BETWEEN 0 AND 6");
                    table.ForeignKey(
                        name: "FK_skus_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_skus_products_tenant_id_product_id",
                        columns: x => new { x.tenant_id, x.product_id },
                        principalSchema: "adastok",
                        principalTable: "products",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "packs",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    label = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    label_key = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    is_base = table.Column<bool>(type: "boolean", nullable: false),
                    factor = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    entry_scale = table.Column<int>(type: "integer", nullable: false),
                    replaces_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    retired_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_packs", x => new { x.tenant_id, x.id });
                    table.UniqueConstraint("AK_packs_tenant_id_sku_id_id", x => new { x.tenant_id, x.sku_id, x.id });
                    table.CheckConstraint("base_is_one", "NOT is_base OR (factor = 1 AND retired_at IS NULL)");
                    table.CheckConstraint("entry_scale_range", "entry_scale BETWEEN 0 AND 6");
                    table.CheckConstraint("factor_range", "factor > 0 AND factor < 100000000000000");
                    table.ForeignKey(
                        name: "FK_packs_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_packs_packs_tenant_id_sku_id_replaces_id",
                        columns: x => new { x.tenant_id, x.sku_id, x.replaces_id },
                        principalSchema: "adastok",
                        principalTable: "packs",
                        principalColumns: new[] { "tenant_id", "sku_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_packs_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "item_codes",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    pack_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    origin = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    added_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_item_codes", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("code_clean", "code = btrim(code) AND code <> ''");
                    table.CheckConstraint("origin_known", "origin IN ('internal','printed')");
                    table.ForeignKey(
                        name: "FK_item_codes_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_item_codes_packs_tenant_id_sku_id_pack_id",
                        columns: x => new { x.tenant_id, x.sku_id, x.pack_id },
                        principalSchema: "adastok",
                        principalTable: "packs",
                        principalColumns: new[] { "tenant_id", "sku_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_item_codes_tenant_id_sku_id_pack_id",
                schema: "adastok",
                table: "item_codes",
                columns: new[] { "tenant_id", "sku_id", "pack_id" });

            migrationBuilder.CreateIndex(
                name: "one_internal_code",
                schema: "adastok",
                table: "item_codes",
                columns: new[] { "tenant_id", "code" },
                unique: true,
                filter: "origin = 'internal'");

            migrationBuilder.CreateIndex(
                name: "one_open_code",
                schema: "adastok",
                table: "item_codes",
                columns: new[] { "tenant_id", "pack_id", "code" },
                unique: true,
                filter: "ended_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "scan_lookup",
                schema: "adastok",
                table: "item_codes",
                columns: new[] { "tenant_id", "code" },
                filter: "ended_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_packs_tenant_id_sku_id_replaces_id",
                schema: "adastok",
                table: "packs",
                columns: new[] { "tenant_id", "sku_id", "replaces_id" });

            migrationBuilder.CreateIndex(
                name: "one_base_pack",
                schema: "adastok",
                table: "packs",
                columns: new[] { "tenant_id", "sku_id" },
                unique: true,
                filter: "is_base");

            migrationBuilder.CreateIndex(
                name: "one_current_pack",
                schema: "adastok",
                table: "packs",
                columns: new[] { "tenant_id", "sku_id", "label_key" },
                unique: true,
                filter: "retired_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "one_active_variant",
                schema: "adastok",
                table: "skus",
                columns: new[] { "tenant_id", "product_id", "option_key" },
                unique: true,
                filter: "active");

            migrationBuilder.CreateIndex(
                name: "one_sku_code",
                schema: "adastok",
                table: "skus",
                columns: new[] { "tenant_id", "code_key" },
                unique: true);

            migrationBuilder.ProtectTenantTable("products", "name", "category");
            migrationBuilder.ProtectTenantTable("skus", "code", "code_key", "active");
            // A pack's label, factor and scale are not on this list, so the app cannot change what an old receipt meant.
            migrationBuilder.ProtectTenantTable("packs", "retired_at");
            migrationBuilder.ProtectTenantTable("item_codes", "ended_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "item_codes",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "packs",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "skus",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "products",
                schema: "adastok");
        }
    }
}
