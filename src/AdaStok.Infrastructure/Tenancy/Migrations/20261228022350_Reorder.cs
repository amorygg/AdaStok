using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class Reorder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "reorder_rules",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    minimum = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    target = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    pack_id = table.Column<Guid>(type: "uuid", nullable: false),
                    supplier_id = table.Column<Guid>(type: "uuid", nullable: true),
                    active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reorder_rules", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("limits_range", "minimum >= 0 AND target >= minimum AND target > 0");
                    table.ForeignKey(
                        name: "FK_reorder_rules_branches_tenant_id_site_id",
                        columns: x => new { x.tenant_id, x.site_id },
                        principalSchema: "adastok",
                        principalTable: "branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_reorder_rules_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_reorder_rules_packs_tenant_id_sku_id_pack_id",
                        columns: x => new { x.tenant_id, x.sku_id, x.pack_id },
                        principalSchema: "adastok",
                        principalTable: "packs",
                        principalColumns: new[] { "tenant_id", "sku_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_reorder_rules_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_reorder_rules_suppliers_tenant_id_supplier_id",
                        columns: x => new { x.tenant_id, x.supplier_id },
                        principalSchema: "adastok",
                        principalTable: "suppliers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "stock_alerts",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    projected = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    opened_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    cleared_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decision = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    order_id = table.Column<Guid>(type: "uuid", nullable: true),
                    transfer_id = table.Column<Guid>(type: "uuid", nullable: true),
                    reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    decided_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_stock_alerts", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_stock_alerts_branches_tenant_id_site_id",
                        columns: x => new { x.tenant_id, x.site_id },
                        principalSchema: "adastok",
                        principalTable: "branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stock_alerts_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stock_alerts_documents_tenant_id_transfer_id",
                        columns: x => new { x.tenant_id, x.transfer_id },
                        principalSchema: "adastok",
                        principalTable: "documents",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stock_alerts_memberships_tenant_id_decided_by_id",
                        columns: x => new { x.tenant_id, x.decided_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stock_alerts_purchase_orders_tenant_id_order_id",
                        columns: x => new { x.tenant_id, x.order_id },
                        principalSchema: "adastok",
                        principalTable: "purchase_orders",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stock_alerts_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_reorder_rules_tenant_id_site_id",
                schema: "adastok",
                table: "reorder_rules",
                columns: new[] { "tenant_id", "site_id" });

            migrationBuilder.CreateIndex(
                name: "IX_reorder_rules_tenant_id_sku_id_pack_id",
                schema: "adastok",
                table: "reorder_rules",
                columns: new[] { "tenant_id", "sku_id", "pack_id" });

            migrationBuilder.CreateIndex(
                name: "IX_reorder_rules_tenant_id_supplier_id",
                schema: "adastok",
                table: "reorder_rules",
                columns: new[] { "tenant_id", "supplier_id" });

            migrationBuilder.CreateIndex(
                name: "one_rule_per_site",
                schema: "adastok",
                table: "reorder_rules",
                columns: new[] { "tenant_id", "sku_id", "site_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_stock_alerts_tenant_id_decided_by_id",
                schema: "adastok",
                table: "stock_alerts",
                columns: new[] { "tenant_id", "decided_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_stock_alerts_tenant_id_order_id",
                schema: "adastok",
                table: "stock_alerts",
                columns: new[] { "tenant_id", "order_id" });

            migrationBuilder.CreateIndex(
                name: "IX_stock_alerts_tenant_id_site_id",
                schema: "adastok",
                table: "stock_alerts",
                columns: new[] { "tenant_id", "site_id" });

            migrationBuilder.CreateIndex(
                name: "IX_stock_alerts_tenant_id_transfer_id",
                schema: "adastok",
                table: "stock_alerts",
                columns: new[] { "tenant_id", "transfer_id" });

            migrationBuilder.CreateIndex(
                name: "one_open_alert",
                schema: "adastok",
                table: "stock_alerts",
                columns: new[] { "tenant_id", "sku_id", "site_id" },
                unique: true,
                filter: "cleared_at IS NULL");

            migrationBuilder.ProtectTenantTable("reorder_rules", "minimum", "target", "pack_id", "supplier_id", "active");
            migrationBuilder.ProtectTenantTable("stock_alerts", "projected", "cleared_at", "decision", "order_id", "transfer_id", "reason", "decided_by_id", "decided_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "reorder_rules",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "stock_alerts",
                schema: "adastok");
        }
    }
}
