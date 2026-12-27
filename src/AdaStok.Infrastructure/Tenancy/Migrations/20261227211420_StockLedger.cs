using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class StockLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "state_known",
                schema: "adastok",
                table: "import_jobs");

            migrationBuilder.CreateTable(
                name: "command_receipts",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    result_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_command_receipts", x => new { x.tenant_id, x.key });
                    table.ForeignKey(
                        name: "FK_command_receipts_memberships_tenant_id_actor_id",
                        columns: x => new { x.tenant_id, x.actor_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "documents",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_by_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    occurred_on = table.Column<DateOnly>(type: "date", nullable: false),
                    reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    import_job_id = table.Column<Guid>(type: "uuid", nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_documents", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_documents_branches_tenant_id_site_id",
                        columns: x => new { x.tenant_id, x.site_id },
                        principalSchema: "adastok",
                        principalTable: "branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_documents_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_documents_import_jobs_tenant_id_import_job_id",
                        columns: x => new { x.tenant_id, x.import_job_id },
                        principalSchema: "adastok",
                        principalTable: "import_jobs",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_documents_memberships_tenant_id_created_by_id",
                        columns: x => new { x.tenant_id, x.created_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "locations",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_locations", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_locations_branches_tenant_id_site_id",
                        columns: x => new { x.tenant_id, x.site_id },
                        principalSchema: "adastok",
                        principalTable: "branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_locations_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "postings",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    command_key = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    posted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()"),
                    reverses_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_postings", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_postings_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_postings_documents_tenant_id_document_id",
                        columns: x => new { x.tenant_id, x.document_id },
                        principalSchema: "adastok",
                        principalTable: "documents",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_postings_memberships_tenant_id_actor_id",
                        columns: x => new { x.tenant_id, x.actor_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_postings_postings_tenant_id_reverses_id",
                        columns: x => new { x.tenant_id, x.reverses_id },
                        principalSchema: "adastok",
                        principalTable: "postings",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "balances",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    location_id = table.Column<Guid>(type: "uuid", nullable: false),
                    on_hand = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_balances", x => new { x.tenant_id, x.sku_id, x.location_id });
                    table.CheckConstraint("never_negative", "on_hand >= 0 AND on_hand < 100000000000000");
                    table.ForeignKey(
                        name: "FK_balances_locations_tenant_id_location_id",
                        columns: x => new { x.tenant_id, x.location_id },
                        principalSchema: "adastok",
                        principalTable: "locations",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_balances_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "document_lines",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_no = table.Column<int>(type: "integer", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    pack_id = table.Column<Guid>(type: "uuid", nullable: false),
                    location_id = table.Column<Guid>(type: "uuid", nullable: false),
                    entered = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: true),
                    factor = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_document_lines", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("quantity_exact", "(entered IS NULL) = (quantity IS NULL) AND (entered IS NULL OR entered >= 0 AND quantity = entered * factor)");
                    table.ForeignKey(
                        name: "FK_document_lines_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_document_lines_documents_tenant_id_document_id",
                        columns: x => new { x.tenant_id, x.document_id },
                        principalSchema: "adastok",
                        principalTable: "documents",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_document_lines_locations_tenant_id_location_id",
                        columns: x => new { x.tenant_id, x.location_id },
                        principalSchema: "adastok",
                        principalTable: "locations",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_document_lines_packs_tenant_id_sku_id_pack_id",
                        columns: x => new { x.tenant_id, x.sku_id, x.pack_id },
                        principalSchema: "adastok",
                        principalTable: "packs",
                        principalColumns: new[] { "tenant_id", "sku_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_document_lines_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "movements",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    posting_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    location_id = table.Column<Guid>(type: "uuid", nullable: false),
                    delta = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    balance_after = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    balance_version = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_movements", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("moves_something", "delta <> 0");
                    table.ForeignKey(
                        name: "FK_movements_document_lines_tenant_id_line_id",
                        columns: x => new { x.tenant_id, x.line_id },
                        principalSchema: "adastok",
                        principalTable: "document_lines",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_movements_locations_tenant_id_location_id",
                        columns: x => new { x.tenant_id, x.location_id },
                        principalSchema: "adastok",
                        principalTable: "locations",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_movements_postings_tenant_id_posting_id",
                        columns: x => new { x.tenant_id, x.posting_id },
                        principalSchema: "adastok",
                        principalTable: "postings",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_movements_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "state_known",
                schema: "adastok",
                table: "import_jobs",
                sql: "state IN ('mapping','review','saved','posted','discarded')");

            migrationBuilder.CreateIndex(
                name: "IX_balances_tenant_id_location_id",
                schema: "adastok",
                table: "balances",
                columns: new[] { "tenant_id", "location_id" });

            migrationBuilder.CreateIndex(
                name: "IX_command_receipts_tenant_id_actor_id",
                schema: "adastok",
                table: "command_receipts",
                columns: new[] { "tenant_id", "actor_id" });

            migrationBuilder.CreateIndex(
                name: "IX_document_lines_tenant_id_document_id_line_no",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "document_id", "line_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_document_lines_tenant_id_location_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "location_id" });

            migrationBuilder.CreateIndex(
                name: "IX_document_lines_tenant_id_sku_id_pack_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "sku_id", "pack_id" });

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_created_by_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "created_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_kind_state_created_at",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "kind", "state", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_number",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_site_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "site_id" });

            migrationBuilder.CreateIndex(
                name: "one_opening_document",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "import_job_id", "site_id" },
                unique: true,
                filter: "import_job_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_locations_tenant_id_site_id_code",
                schema: "adastok",
                table: "locations",
                columns: new[] { "tenant_id", "site_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_movements_tenant_id_line_id",
                schema: "adastok",
                table: "movements",
                columns: new[] { "tenant_id", "line_id" });

            migrationBuilder.CreateIndex(
                name: "IX_movements_tenant_id_location_id",
                schema: "adastok",
                table: "movements",
                columns: new[] { "tenant_id", "location_id" });

            migrationBuilder.CreateIndex(
                name: "IX_movements_tenant_id_posting_id",
                schema: "adastok",
                table: "movements",
                columns: new[] { "tenant_id", "posting_id" });

            migrationBuilder.CreateIndex(
                name: "IX_movements_tenant_id_sku_id_location_id_balance_version",
                schema: "adastok",
                table: "movements",
                columns: new[] { "tenant_id", "sku_id", "location_id", "balance_version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_postings_tenant_id_actor_id",
                schema: "adastok",
                table: "postings",
                columns: new[] { "tenant_id", "actor_id" });

            migrationBuilder.CreateIndex(
                name: "IX_postings_tenant_id_document_id",
                schema: "adastok",
                table: "postings",
                columns: new[] { "tenant_id", "document_id" });

            migrationBuilder.CreateIndex(
                name: "one_reversal",
                schema: "adastok",
                table: "postings",
                columns: new[] { "tenant_id", "reverses_id" },
                unique: true,
                filter: "reverses_id IS NOT NULL");

            migrationBuilder.AddMissingLocations();
            migrationBuilder.ProtectTenantTable("locations");
            migrationBuilder.ProtectTenantTable("documents", "state", "version", "reason", "occurred_on");
            migrationBuilder.ProtectTenantTable("document_lines", "entered", "quantity");
            migrationBuilder.ProtectTenantTable("postings");
            migrationBuilder.ProtectTenantTable("movements");
            migrationBuilder.ProtectTenantTable("balances");
            migrationBuilder.ProtectTenantTable("command_receipts");
            // Stock is only created by a movement. Without this, the app could insert a balance out of nothing.
            migrationBuilder.Sql("REVOKE INSERT ON adastok.balances FROM adastok_app;");
            migrationBuilder.MakeAppendOnly("postings");
            migrationBuilder.MakeAppendOnly("movements");
            migrationBuilder.MakeAppendOnly("command_receipts");
            migrationBuilder.AddLedgerEngine();
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP VIEW adastok.ledger_mismatches; DROP TRIGGER apply_movement ON adastok.movements; DROP FUNCTION adastok.apply_movement(), adastok.lock_positions(uuid[], uuid[]); DROP TABLE adastok.document_counters;");

            migrationBuilder.DropTable(
                name: "balances",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "command_receipts",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "movements",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "document_lines",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "postings",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "locations",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "documents",
                schema: "adastok");

            migrationBuilder.DropCheckConstraint(
                name: "state_known",
                schema: "adastok",
                table: "import_jobs");

            migrationBuilder.AddCheckConstraint(
                name: "state_known",
                schema: "adastok",
                table: "import_jobs",
                sql: "state IN ('mapping','review','saved','discarded')");
        }
    }
}
