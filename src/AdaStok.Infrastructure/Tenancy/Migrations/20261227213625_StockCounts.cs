using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class StockCounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "count_id",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "stock_counts",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    created_by_id = table.Column<Guid>(type: "uuid", nullable: false),
                    counter_id = table.Column<Guid>(type: "uuid", nullable: false),
                    strict = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reviewer_id = table.Column<Guid>(type: "uuid", nullable: true),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_stock_counts", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "FK_stock_counts_branches_tenant_id_site_id",
                        columns: x => new { x.tenant_id, x.site_id },
                        principalSchema: "adastok",
                        principalTable: "branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stock_counts_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stock_counts_memberships_tenant_id_counter_id",
                        columns: x => new { x.tenant_id, x.counter_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stock_counts_memberships_tenant_id_created_by_id",
                        columns: x => new { x.tenant_id, x.created_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stock_counts_memberships_tenant_id_reviewer_id",
                        columns: x => new { x.tenant_id, x.reviewer_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "count_lines",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    count_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    location_id = table.Column<Guid>(type: "uuid", nullable: false),
                    attempt = table.Column<int>(type: "integer", nullable: false),
                    expected = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    snapshot_version = table.Column<long>(type: "bigint", nullable: false),
                    counted = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: true),
                    entries = table.Column<string>(type: "jsonb", nullable: false),
                    counted_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    counted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    added_by_counter = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_count_lines", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("counted_by_someone", "(counted IS NULL) = (counted_by_id IS NULL) AND (counted IS NULL OR counted >= 0)");
                    table.ForeignKey(
                        name: "FK_count_lines_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_count_lines_locations_tenant_id_location_id",
                        columns: x => new { x.tenant_id, x.location_id },
                        principalSchema: "adastok",
                        principalTable: "locations",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_count_lines_memberships_tenant_id_counted_by_id",
                        columns: x => new { x.tenant_id, x.counted_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_count_lines_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_count_lines_stock_counts_tenant_id_count_id",
                        columns: x => new { x.tenant_id, x.count_id },
                        principalSchema: "adastok",
                        principalTable: "stock_counts",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "count_attempts",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    attempt = table.Column<int>(type: "integer", nullable: false),
                    expected = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    counted = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    counted_by_id = table.Column<Guid>(type: "uuid", nullable: false),
                    counted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_count_attempts", x => new { x.tenant_id, x.line_id, x.attempt });
                    table.ForeignKey(
                        name: "FK_count_attempts_count_lines_tenant_id_line_id",
                        columns: x => new { x.tenant_id, x.line_id },
                        principalSchema: "adastok",
                        principalTable: "count_lines",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_count_attempts_memberships_tenant_id_counted_by_id",
                        columns: x => new { x.tenant_id, x.counted_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "one_correction_per_count",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "count_id" },
                unique: true,
                filter: "count_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_count_attempts_tenant_id_counted_by_id",
                schema: "adastok",
                table: "count_attempts",
                columns: new[] { "tenant_id", "counted_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_count_lines_tenant_id_count_id_sku_id_location_id",
                schema: "adastok",
                table: "count_lines",
                columns: new[] { "tenant_id", "count_id", "sku_id", "location_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_count_lines_tenant_id_counted_by_id",
                schema: "adastok",
                table: "count_lines",
                columns: new[] { "tenant_id", "counted_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_count_lines_tenant_id_location_id",
                schema: "adastok",
                table: "count_lines",
                columns: new[] { "tenant_id", "location_id" });

            migrationBuilder.CreateIndex(
                name: "IX_count_lines_tenant_id_sku_id",
                schema: "adastok",
                table: "count_lines",
                columns: new[] { "tenant_id", "sku_id" });

            migrationBuilder.CreateIndex(
                name: "IX_stock_counts_tenant_id_counter_id",
                schema: "adastok",
                table: "stock_counts",
                columns: new[] { "tenant_id", "counter_id" });

            migrationBuilder.CreateIndex(
                name: "IX_stock_counts_tenant_id_created_by_id",
                schema: "adastok",
                table: "stock_counts",
                columns: new[] { "tenant_id", "created_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_stock_counts_tenant_id_number",
                schema: "adastok",
                table: "stock_counts",
                columns: new[] { "tenant_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_stock_counts_tenant_id_reviewer_id",
                schema: "adastok",
                table: "stock_counts",
                columns: new[] { "tenant_id", "reviewer_id" });

            migrationBuilder.CreateIndex(
                name: "IX_stock_counts_tenant_id_site_id",
                schema: "adastok",
                table: "stock_counts",
                columns: new[] { "tenant_id", "site_id" });

            migrationBuilder.CreateIndex(
                name: "IX_stock_counts_tenant_id_state_counter_id",
                schema: "adastok",
                table: "stock_counts",
                columns: new[] { "tenant_id", "state", "counter_id" });

            migrationBuilder.AddForeignKey(
                name: "FK_documents_stock_counts_tenant_id_count_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "count_id" },
                principalSchema: "adastok",
                principalTable: "stock_counts",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.ProtectTenantTable("stock_counts", "state", "counter_id", "submitted_at", "reviewer_id", "closed_at", "reason", "version");
            migrationBuilder.ProtectTenantTable("count_lines", "attempt", "expected", "snapshot_version", "counted", "entries", "counted_by_id", "counted_at");
            migrationBuilder.ProtectTenantTable("count_attempts");
            migrationBuilder.MakeAppendOnly("count_attempts");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_documents_stock_counts_tenant_id_count_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropTable(
                name: "count_attempts",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "count_lines",
                schema: "adastok");

            migrationBuilder.DropTable(
                name: "stock_counts",
                schema: "adastok");

            migrationBuilder.DropIndex(
                name: "one_correction_per_count",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "count_id",
                schema: "adastok",
                table: "documents");
        }
    }
}
