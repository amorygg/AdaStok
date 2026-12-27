using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class OpeningImports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "import_jobs",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    file_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    sheet_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ignored_sheets = table.Column<string[]>(type: "text[]", nullable: false),
                    fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    headers = table.Column<string[]>(type: "text[]", nullable: false),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    mapping = table.Column<string>(type: "jsonb", nullable: true),
                    site_names = table.Column<string>(type: "jsonb", nullable: false),
                    counted_on = table.Column<DateOnly>(type: "date", nullable: false),
                    assigned_to_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    saved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_jobs", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("state_known", "state IN ('mapping','review','saved','discarded')");
                    table.ForeignKey(
                        name: "FK_import_jobs_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_jobs_memberships_tenant_id_assigned_to_id",
                        columns: x => new { x.tenant_id, x.assigned_to_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "import_rows",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    row_no = table.Column<int>(type: "integer", nullable: false),
                    cells = table.Column<string[]>(type: "text[]", nullable: false),
                    kinds = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    excluded = table.Column<bool>(type: "boolean", nullable: false),
                    confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: true),
                    pack_id = table.Column<Guid>(type: "uuid", nullable: true),
                    site_id = table.Column<Guid>(type: "uuid", nullable: true),
                    quantity = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: true),
                    note = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    decided_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_rows", x => new { x.tenant_id, x.job_id, x.row_no });
                    table.CheckConstraint("decision_has_reason", "NOT excluded OR note IS NOT NULL");
                    table.ForeignKey(
                        name: "FK_import_rows_branches_tenant_id_site_id",
                        columns: x => new { x.tenant_id, x.site_id },
                        principalSchema: "adastok",
                        principalTable: "branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_rows_import_jobs_tenant_id_job_id",
                        columns: x => new { x.tenant_id, x.job_id },
                        principalSchema: "adastok",
                        principalTable: "import_jobs",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_rows_memberships_tenant_id_decided_by_id",
                        columns: x => new { x.tenant_id, x.decided_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_rows_packs_tenant_id_sku_id_pack_id",
                        columns: x => new { x.tenant_id, x.sku_id, x.pack_id },
                        principalSchema: "adastok",
                        principalTable: "packs",
                        principalColumns: new[] { "tenant_id", "sku_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "opening_positions",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    saved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    released_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_opening_positions", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("quantity_range", "quantity >= 0 AND quantity < 100000000000000");
                    table.ForeignKey(
                        name: "FK_opening_positions_branches_tenant_id_site_id",
                        columns: x => new { x.tenant_id, x.site_id },
                        principalSchema: "adastok",
                        principalTable: "branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_opening_positions_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_opening_positions_import_jobs_tenant_id_job_id",
                        columns: x => new { x.tenant_id, x.job_id },
                        principalSchema: "adastok",
                        principalTable: "import_jobs",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_opening_positions_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_import_jobs_tenant_id_assigned_to_id",
                schema: "adastok",
                table: "import_jobs",
                columns: new[] { "tenant_id", "assigned_to_id" });

            migrationBuilder.CreateIndex(
                name: "IX_import_jobs_tenant_id_number",
                schema: "adastok",
                table: "import_jobs",
                columns: new[] { "tenant_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "one_open_file",
                schema: "adastok",
                table: "import_jobs",
                columns: new[] { "tenant_id", "fingerprint" },
                unique: true,
                filter: "state <> 'discarded'");

            migrationBuilder.CreateIndex(
                name: "IX_import_rows_tenant_id_decided_by_id",
                schema: "adastok",
                table: "import_rows",
                columns: new[] { "tenant_id", "decided_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_import_rows_tenant_id_site_id",
                schema: "adastok",
                table: "import_rows",
                columns: new[] { "tenant_id", "site_id" });

            migrationBuilder.CreateIndex(
                name: "IX_import_rows_tenant_id_sku_id_pack_id",
                schema: "adastok",
                table: "import_rows",
                columns: new[] { "tenant_id", "sku_id", "pack_id" });

            migrationBuilder.CreateIndex(
                name: "IX_opening_positions_tenant_id_job_id",
                schema: "adastok",
                table: "opening_positions",
                columns: new[] { "tenant_id", "job_id" });

            migrationBuilder.CreateIndex(
                name: "IX_opening_positions_tenant_id_site_id",
                schema: "adastok",
                table: "opening_positions",
                columns: new[] { "tenant_id", "site_id" });

            migrationBuilder.CreateIndex(
                name: "one_opening_per_position",
                schema: "adastok",
                table: "opening_positions",
                columns: new[] { "tenant_id", "sku_id", "site_id" },
                unique: true,
                filter: "released_at IS NULL");

            // The cells a file contained are not on these lists, so a decision can never overwrite the evidence.
            migrationBuilder.ProtectTenantTable("import_jobs", "state", "mapping", "site_names", "assigned_to_id", "version", "saved_at");
            migrationBuilder.ProtectTenantTable("import_rows", "excluded", "confirmed", "sku_id", "pack_id", "site_id", "quantity", "note", "decided_by_id", "decided_at");
            migrationBuilder.ProtectTenantTable("opening_positions", "released_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "import_rows",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "opening_positions",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "import_jobs",
                schema: "adastok");
        }
    }
}
