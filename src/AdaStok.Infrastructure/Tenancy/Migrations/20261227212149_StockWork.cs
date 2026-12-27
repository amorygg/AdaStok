using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class StockWork : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Documents saved before this version belong to the person who made them.
            migrationBuilder.Sql("""
                ALTER TABLE adastok.documents ADD COLUMN assigned_to_id uuid;
                ALTER TABLE adastok.documents NO FORCE ROW LEVEL SECURITY;
                UPDATE adastok.documents SET assigned_to_id = created_by_id;
                ALTER TABLE adastok.documents FORCE ROW LEVEL SECURITY;
                ALTER TABLE adastok.documents ALTER COLUMN assigned_to_id SET NOT NULL;
                """);

            migrationBuilder.AddColumn<Guid>(
                name: "last_scan_key",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "note",
                schema: "adastok",
                table: "documents",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "replaces_id",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "scan_adds_one",
                schema: "adastok",
                table: "documents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "separate_reason",
                schema: "adastok",
                table: "documents",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "slip_no",
                schema: "adastok",
                table: "documents",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "supplier_id",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "removed",
                schema: "adastok",
                table: "document_lines",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "suppliers",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    name_key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_suppliers", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_suppliers_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "supplier_slip_claims",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    supplier_id = table.Column<Guid>(type: "uuid", nullable: false),
                    slip_key = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    released_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_supplier_slip_claims", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_supplier_slip_claims_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_supplier_slip_claims_documents_tenant_id_document_id",
                        columns: x => new { x.tenant_id, x.document_id },
                        principalSchema: "adastok",
                        principalTable: "documents",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_supplier_slip_claims_suppliers_tenant_id_supplier_id",
                        columns: x => new { x.tenant_id, x.supplier_id },
                        principalSchema: "adastok",
                        principalTable: "suppliers",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_assigned_to_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "assigned_to_id" });

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_supplier_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "supplier_id" });

            migrationBuilder.CreateIndex(
                name: "one_replacement",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "replaces_id" },
                unique: true,
                filter: "replaces_id IS NOT NULL AND state <> 'void'");

            migrationBuilder.CreateIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "document_id", "pack_id" },
                unique: true,
                filter: "NOT removed");

            migrationBuilder.CreateIndex(
                name: "IX_supplier_slip_claims_tenant_id_document_id",
                schema: "adastok",
                table: "supplier_slip_claims",
                columns: new[] { "tenant_id", "document_id" });

            migrationBuilder.CreateIndex(
                name: "one_receipt_per_slip",
                schema: "adastok",
                table: "supplier_slip_claims",
                columns: new[] { "tenant_id", "supplier_id", "slip_key" },
                unique: true,
                filter: "released_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_suppliers_tenant_id_name_key",
                schema: "adastok",
                table: "suppliers",
                columns: new[] { "tenant_id", "name_key" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_documents_documents_tenant_id_replaces_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "replaces_id" },
                principalSchema: "adastok",
                principalTable: "documents",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_documents_memberships_tenant_id_assigned_to_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "assigned_to_id" },
                principalSchema: "adastok",
                principalTable: "memberships",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_documents_suppliers_tenant_id_supplier_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "supplier_id" },
                principalSchema: "adastok",
                principalTable: "suppliers",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.ProtectTenantTable("suppliers");
            migrationBuilder.ProtectTenantTable("supplier_slip_claims", "released_at");
            migrationBuilder.Sql("GRANT UPDATE (assigned_to_id, scan_adds_one, last_scan_key, separate_reason) ON adastok.documents TO adastok_app; GRANT UPDATE (removed) ON adastok.document_lines TO adastok_app;");
            migrationBuilder.FreezeFinishedDocuments();
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER finished_document ON adastok.documents; DROP TRIGGER finished_lines ON adastok.document_lines; DROP FUNCTION adastok.keep_finished_document(), adastok.keep_finished_lines();");

            migrationBuilder.DropForeignKey(
                name: "FK_documents_documents_tenant_id_replaces_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropForeignKey(
                name: "FK_documents_memberships_tenant_id_assigned_to_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropForeignKey(
                name: "FK_documents_suppliers_tenant_id_supplier_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropTable(
                name: "supplier_slip_claims",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "suppliers",
                schema: "adastok");

            migrationBuilder.DropIndex(
                name: "IX_documents_tenant_id_assigned_to_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_documents_tenant_id_supplier_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "one_replacement",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropColumn(
                name: "assigned_to_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "last_scan_key",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "note",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "replaces_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "scan_adds_one",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "separate_reason",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "slip_no",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "supplier_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "removed",
                schema: "adastok",
                table: "document_lines");
        }
    }
}
