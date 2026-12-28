using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class PurchaseOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "contact",
                schema: "adastok",
                table: "suppliers",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "lead_days",
                schema: "adastok",
                table: "suppliers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "order_id",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "order_line_id",
                schema: "adastok",
                table: "document_lines",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "purchase_orders",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    supplier_id = table.Column<Guid>(type: "uuid", nullable: false),
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    expected_on = table.Column<DateOnly>(type: "date", nullable: false),
                    note = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    created_by_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    editors = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    approved_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_purchase_orders", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_purchase_orders_branches_tenant_id_site_id",
                        columns: x => new { x.tenant_id, x.site_id },
                        principalSchema: "adastok",
                        principalTable: "branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_purchase_orders_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_purchase_orders_memberships_tenant_id_approved_by_id",
                        columns: x => new { x.tenant_id, x.approved_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_purchase_orders_memberships_tenant_id_created_by_id",
                        columns: x => new { x.tenant_id, x.created_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_purchase_orders_suppliers_tenant_id_supplier_id",
                        columns: x => new { x.tenant_id, x.supplier_id },
                        principalSchema: "adastok",
                        principalTable: "suppliers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "purchase_lines",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_no = table.Column<int>(type: "integer", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    pack_id = table.Column<Guid>(type: "uuid", nullable: false),
                    factor = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    entered = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: true),
                    quantity = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: true),
                    price = table.Column<decimal>(type: "numeric(20,4)", precision: 20, scale: 4, nullable: true),
                    closed_short = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    removed = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_purchase_lines", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("closed_short_range", "closed_short >= 0 AND closed_short <= coalesce(quantity, 0)");
                    table.CheckConstraint("price_range", "price >= 0");
                    table.CheckConstraint("quantity_exact", "(entered IS NULL) = (quantity IS NULL) AND (entered IS NULL OR entered >= 0 AND quantity = entered * factor)");
                    table.ForeignKey(
                        name: "FK_purchase_lines_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_purchase_lines_packs_tenant_id_sku_id_pack_id",
                        columns: x => new { x.tenant_id, x.sku_id, x.pack_id },
                        principalSchema: "adastok",
                        principalTable: "packs",
                        principalColumns: new[] { "tenant_id", "sku_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_purchase_lines_purchase_orders_tenant_id_order_id",
                        columns: x => new { x.tenant_id, x.order_id },
                        principalSchema: "adastok",
                        principalTable: "purchase_orders",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_purchase_lines_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "lead_days_range",
                schema: "adastok",
                table: "suppliers",
                sql: "lead_days BETWEEN 0 AND 365");

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_order_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "order_id" });

            migrationBuilder.CreateIndex(
                name: "IX_document_lines_tenant_id_order_line_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "order_line_id" });

            migrationBuilder.CreateIndex(
                name: "IX_purchase_lines_tenant_id_order_id_line_no",
                schema: "adastok",
                table: "purchase_lines",
                columns: new[] { "tenant_id", "order_id", "line_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_purchase_lines_tenant_id_sku_id_pack_id",
                schema: "adastok",
                table: "purchase_lines",
                columns: new[] { "tenant_id", "sku_id", "pack_id" });

            migrationBuilder.CreateIndex(
                name: "one_order_line_per_item",
                schema: "adastok",
                table: "purchase_lines",
                columns: new[] { "tenant_id", "order_id", "sku_id" },
                unique: true,
                filter: "NOT removed");

            migrationBuilder.CreateIndex(
                name: "IX_purchase_orders_tenant_id_approved_by_id",
                schema: "adastok",
                table: "purchase_orders",
                columns: new[] { "tenant_id", "approved_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_purchase_orders_tenant_id_created_by_id",
                schema: "adastok",
                table: "purchase_orders",
                columns: new[] { "tenant_id", "created_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_purchase_orders_tenant_id_number",
                schema: "adastok",
                table: "purchase_orders",
                columns: new[] { "tenant_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_purchase_orders_tenant_id_site_id",
                schema: "adastok",
                table: "purchase_orders",
                columns: new[] { "tenant_id", "site_id" });

            migrationBuilder.CreateIndex(
                name: "IX_purchase_orders_tenant_id_state_expected_on",
                schema: "adastok",
                table: "purchase_orders",
                columns: new[] { "tenant_id", "state", "expected_on" });

            migrationBuilder.CreateIndex(
                name: "IX_purchase_orders_tenant_id_supplier_id",
                schema: "adastok",
                table: "purchase_orders",
                columns: new[] { "tenant_id", "supplier_id" });

            migrationBuilder.AddForeignKey(
                name: "FK_document_lines_purchase_lines_tenant_id_order_line_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "order_line_id" },
                principalSchema: "adastok",
                principalTable: "purchase_lines",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_documents_purchase_orders_tenant_id_order_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "order_id" },
                principalSchema: "adastok",
                principalTable: "purchase_orders",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.ProtectTenantTable("purchase_orders", "state", "expected_on", "note", "editors", "approved_by_id", "approved_at", "sent_at", "reason", "version");
            migrationBuilder.ProtectTenantTable("purchase_lines", "entered", "quantity", "price", "closed_short", "removed");
            migrationBuilder.Sql("GRANT UPDATE (name, name_key, contact, lead_days) ON adastok.suppliers TO adastok_app; GRANT UPDATE (order_line_id) ON adastok.document_lines TO adastok_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_document_lines_purchase_lines_tenant_id_order_line_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropForeignKey(
                name: "FK_documents_purchase_orders_tenant_id_order_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropTable(
                name: "purchase_lines",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "purchase_orders",
                schema: "adastok");

            migrationBuilder.DropCheckConstraint(
                name: "lead_days_range",
                schema: "adastok",
                table: "suppliers");

            migrationBuilder.DropIndex(
                name: "IX_documents_tenant_id_order_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_document_lines_tenant_id_order_line_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropColumn(
                name: "contact",
                schema: "adastok",
                table: "suppliers");

            migrationBuilder.DropColumn(
                name: "lead_days",
                schema: "adastok",
                table: "suppliers");

            migrationBuilder.DropColumn(
                name: "order_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "order_line_id",
                schema: "adastok",
                table: "document_lines");
        }
    }
}
