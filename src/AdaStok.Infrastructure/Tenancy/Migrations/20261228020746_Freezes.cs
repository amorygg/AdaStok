using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class Freezes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "position_freezes",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    location_id = table.Column<Guid>(type: "uuid", nullable: false),
                    count_id = table.Column<Guid>(type: "uuid", nullable: false),
                    observed = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    promised = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    started_by_id = table.Column<Guid>(type: "uuid", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    resolution = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_position_freezes", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("fewer_than_promised", "observed >= 0 AND observed < promised");
                    table.ForeignKey(
                        name: "FK_position_freezes_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_position_freezes_locations_tenant_id_location_id",
                        columns: x => new { x.tenant_id, x.location_id },
                        principalSchema: "adastok",
                        principalTable: "locations",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_position_freezes_memberships_tenant_id_ended_by_id",
                        columns: x => new { x.tenant_id, x.ended_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_position_freezes_memberships_tenant_id_started_by_id",
                        columns: x => new { x.tenant_id, x.started_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_position_freezes_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_position_freezes_stock_counts_tenant_id_count_id",
                        columns: x => new { x.tenant_id, x.count_id },
                        principalSchema: "adastok",
                        principalTable: "stock_counts",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_position_freezes_tenant_id_count_id",
                schema: "adastok",
                table: "position_freezes",
                columns: new[] { "tenant_id", "count_id" });

            migrationBuilder.CreateIndex(
                name: "IX_position_freezes_tenant_id_ended_by_id",
                schema: "adastok",
                table: "position_freezes",
                columns: new[] { "tenant_id", "ended_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_position_freezes_tenant_id_location_id",
                schema: "adastok",
                table: "position_freezes",
                columns: new[] { "tenant_id", "location_id" });

            migrationBuilder.CreateIndex(
                name: "IX_position_freezes_tenant_id_started_by_id",
                schema: "adastok",
                table: "position_freezes",
                columns: new[] { "tenant_id", "started_by_id" });

            migrationBuilder.CreateIndex(
                name: "one_open_freeze",
                schema: "adastok",
                table: "position_freezes",
                columns: new[] { "tenant_id", "sku_id", "location_id" },
                unique: true,
                filter: "ended_at IS NULL");

            migrationBuilder.ProtectTenantTable("position_freezes", "ended_at", "ended_by_id", "resolution");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "position_freezes",
                schema: "adastok");
        }
    }
}
