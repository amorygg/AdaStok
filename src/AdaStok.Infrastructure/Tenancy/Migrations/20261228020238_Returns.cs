using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class Returns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "exchange_id",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "origin_line_id",
                schema: "adastok",
                table: "document_lines",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "exchanges",
                schema: "adastok",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    return_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    created_by_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_exchanges", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("quantity_positive", "quantity > 0");
                    table.ForeignKey(
                        name: "FK_exchanges_businesses_tenant_id",
                        column: x => x.tenant_id,
                        principalSchema: "adastok",
                        principalTable: "businesses",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_exchanges_documents_tenant_id_return_id",
                        columns: x => new { x.tenant_id, x.return_id },
                        principalSchema: "adastok",
                        principalTable: "documents",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_exchanges_memberships_tenant_id_created_by_id",
                        columns: x => new { x.tenant_id, x.created_by_id },
                        principalSchema: "adastok",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_exchanges_skus_tenant_id_sku_id",
                        columns: x => new { x.tenant_id, x.sku_id },
                        principalSchema: "adastok",
                        principalTable: "skus",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_exchange_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "exchange_id" });

            migrationBuilder.CreateIndex(
                name: "IX_document_lines_tenant_id_origin_line_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "origin_line_id" });

            migrationBuilder.CreateIndex(
                name: "IX_exchanges_tenant_id_created_by_id",
                schema: "adastok",
                table: "exchanges",
                columns: new[] { "tenant_id", "created_by_id" });

            migrationBuilder.CreateIndex(
                name: "IX_exchanges_tenant_id_number",
                schema: "adastok",
                table: "exchanges",
                columns: new[] { "tenant_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_exchanges_tenant_id_return_id",
                schema: "adastok",
                table: "exchanges",
                columns: new[] { "tenant_id", "return_id" });

            migrationBuilder.CreateIndex(
                name: "IX_exchanges_tenant_id_sku_id",
                schema: "adastok",
                table: "exchanges",
                columns: new[] { "tenant_id", "sku_id" });

            migrationBuilder.AddForeignKey(
                name: "FK_document_lines_document_lines_tenant_id_origin_line_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "origin_line_id" },
                principalSchema: "adastok",
                principalTable: "document_lines",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_documents_exchanges_tenant_id_exchange_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "exchange_id" },
                principalSchema: "adastok",
                principalTable: "exchanges",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.ProtectTenantTable("exchanges", "closed_at", "reason");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_document_lines_document_lines_tenant_id_origin_line_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropForeignKey(
                name: "FK_documents_exchanges_tenant_id_exchange_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropTable(
                name: "exchanges",
                schema: "adastok");

            migrationBuilder.DropIndex(
                name: "IX_documents_tenant_id_exchange_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_document_lines_tenant_id_origin_line_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropColumn(
                name: "exchange_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "origin_line_id",
                schema: "adastok",
                table: "document_lines");
        }
    }
}
