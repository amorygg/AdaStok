using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class Reservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "moves_something",
                schema: "adastok",
                table: "movements");

            migrationBuilder.DropIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.AddColumn<Guid>(
                name: "hold_id",
                schema: "adastok",
                table: "movements",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "reserved_after",
                schema: "adastok",
                table: "movements",
                type: "numeric(20,6)",
                precision: 20,
                scale: 6,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "reserved_delta",
                schema: "adastok",
                table: "movements",
                type: "numeric(20,6)",
                precision: 20,
                scale: 6,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AlterColumn<Guid>(
                name: "identity_user_id",
                schema: "adastok",
                table: "memberships",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<bool>(
                name: "automatic",
                schema: "adastok",
                table: "memberships",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateOnly>(
                name: "due_on",
                schema: "adastok",
                table: "documents",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "parent_id",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "party",
                schema: "adastok",
                table: "documents",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "hold_id",
                schema: "adastok",
                table: "document_lines",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "reserved",
                schema: "adastok",
                table: "balances",
                type: "numeric(20,6)",
                precision: 20,
                scale: 6,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateTable(
                name: "holds",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    location_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    remaining = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_holds", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("remaining_range", "quantity > 0 AND remaining >= 0 AND remaining <= quantity");
                    table.ForeignKey(
                        name: "FK_holds_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_holds_document_lines_tenant_id_id",
                        columns: x => new { x.tenant_id, x.id },
                        principalSchema: "adastok",
                        principalTable: "document_lines",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_holds_documents_tenant_id_document_id",
                        columns: x => new { x.tenant_id, x.document_id },
                        principalSchema: "adastok",
                        principalTable: "documents",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_holds_locations_tenant_id_location_id",
                        columns: x => new { x.tenant_id, x.location_id },
                        principalSchema: "adastok",
                        principalTable: "locations",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_holds_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_movements_tenant_id_hold_id",
                schema: "adastok",
                table: "movements",
                columns: new[] { "tenant_id", "hold_id" });

            migrationBuilder.AddCheckConstraint(
                name: "moves_something",
                schema: "adastok",
                table: "movements",
                sql: "delta <> 0 OR reserved_delta <> 0");

            migrationBuilder.AddCheckConstraint(
                name: "reserved_for_someone",
                schema: "adastok",
                table: "movements",
                sql: "(reserved_delta <> 0) = (hold_id IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "one_app_member",
                schema: "adastok",
                table: "memberships",
                column: "tenant_id",
                unique: true,
                filter: "automatic");

            migrationBuilder.AddCheckConstraint(
                name: "person_or_app",
                schema: "adastok",
                table: "memberships",
                sql: "automatic = (identity_user_id IS NULL) AND NOT (automatic AND active)");

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_parent_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "parent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_document_lines_tenant_id_hold_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "hold_id" });

            migrationBuilder.CreateIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "document_id", "pack_id", "hold_id" },
                unique: true,
                filter: "NOT removed")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.AddCheckConstraint(
                name: "reserved_is_there",
                schema: "adastok",
                table: "balances",
                sql: "reserved >= 0 AND reserved <= on_hand");

            migrationBuilder.CreateIndex(
                name: "IX_holds_tenant_id_document_id",
                schema: "adastok",
                table: "holds",
                columns: new[] { "tenant_id", "document_id" });

            migrationBuilder.CreateIndex(
                name: "IX_holds_tenant_id_location_id",
                schema: "adastok",
                table: "holds",
                columns: new[] { "tenant_id", "location_id" });

            migrationBuilder.CreateIndex(
                name: "IX_holds_tenant_id_sku_id",
                schema: "adastok",
                table: "holds",
                columns: new[] { "tenant_id", "sku_id" });

            migrationBuilder.CreateIndex(
                name: "open_holds_by_time",
                schema: "adastok",
                table: "holds",
                column: "expires_at",
                filter: "remaining > 0");

            migrationBuilder.AddForeignKey(
                name: "FK_document_lines_holds_tenant_id_hold_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "hold_id" },
                principalSchema: "adastok",
                principalTable: "holds",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_documents_documents_tenant_id_parent_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "parent_id" },
                principalSchema: "adastok",
                principalTable: "documents",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_movements_holds_tenant_id_hold_id",
                schema: "adastok",
                table: "movements",
                columns: new[] { "tenant_id", "hold_id" },
                principalSchema: "adastok",
                principalTable: "holds",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.ProtectTenantTable("holds", "expires_at");
            migrationBuilder.AddReservations();
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_document_lines_holds_tenant_id_hold_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropForeignKey(
                name: "FK_documents_documents_tenant_id_parent_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropForeignKey(
                name: "FK_movements_holds_tenant_id_hold_id",
                schema: "adastok",
                table: "movements");

            migrationBuilder.DropTable(
                name: "holds",
                schema: "adastok");

            migrationBuilder.DropIndex(
                name: "IX_movements_tenant_id_hold_id",
                schema: "adastok",
                table: "movements");

            migrationBuilder.DropCheckConstraint(
                name: "moves_something",
                schema: "adastok",
                table: "movements");

            migrationBuilder.DropCheckConstraint(
                name: "reserved_for_someone",
                schema: "adastok",
                table: "movements");

            migrationBuilder.DropIndex(
                name: "one_app_member",
                schema: "adastok",
                table: "memberships");

            migrationBuilder.DropCheckConstraint(
                name: "person_or_app",
                schema: "adastok",
                table: "memberships");

            migrationBuilder.DropIndex(
                name: "IX_documents_tenant_id_parent_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_document_lines_tenant_id_hold_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropCheckConstraint(
                name: "reserved_is_there",
                schema: "adastok",
                table: "balances");

            migrationBuilder.DropColumn(
                name: "hold_id",
                schema: "adastok",
                table: "movements");

            migrationBuilder.DropColumn(
                name: "reserved_after",
                schema: "adastok",
                table: "movements");

            migrationBuilder.DropColumn(
                name: "reserved_delta",
                schema: "adastok",
                table: "movements");

            migrationBuilder.DropColumn(
                name: "automatic",
                schema: "adastok",
                table: "memberships");

            migrationBuilder.DropColumn(
                name: "due_on",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "parent_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "party",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "hold_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropColumn(
                name: "reserved",
                schema: "adastok",
                table: "balances");

            migrationBuilder.AlterColumn<Guid>(
                name: "identity_user_id",
                schema: "adastok",
                table: "memberships",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "moves_something",
                schema: "adastok",
                table: "movements",
                sql: "delta <> 0");

            migrationBuilder.CreateIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "document_id", "pack_id" },
                unique: true,
                filter: "NOT removed");
        }
    }
}
