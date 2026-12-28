using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class Places : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.AddColumn<Guid>(
                name: "location_id",
                schema: "adastok",
                table: "stock_counts",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<bool>(
                name: "active",
                schema: "adastok",
                table: "locations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "is_main",
                schema: "adastok",
                table: "locations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "name",
                schema: "adastok",
                table: "locations",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "place_id",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "to_place_id",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "condition",
                schema: "adastok",
                table: "document_lines",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "good");

            migrationBuilder.AddColumn<Guid>(
                name: "source_line_id",
                schema: "adastok",
                table: "document_lines",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "to_location_id",
                schema: "adastok",
                table: "document_lines",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_stock_counts_tenant_id_location_id",
                schema: "adastok",
                table: "stock_counts",
                columns: new[] { "tenant_id", "location_id" });

            migrationBuilder.CreateIndex(
                name: "one_main_place",
                schema: "adastok",
                table: "locations",
                columns: new[] { "tenant_id", "site_id" },
                unique: true,
                filter: "is_main");

            migrationBuilder.CreateIndex(
                name: "one_quarantine",
                schema: "adastok",
                table: "locations",
                columns: new[] { "tenant_id", "site_id" },
                unique: true,
                filter: "kind = 'quarantine'");

            migrationBuilder.AddCheckConstraint(
                name: "main_is_for_sale",
                schema: "adastok",
                table: "locations",
                sql: "NOT is_main OR (kind = 'sellable' AND active)");

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_place_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "place_id" });

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_to_place_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "to_place_id" });

            migrationBuilder.CreateIndex(
                name: "IX_document_lines_tenant_id_source_line_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "source_line_id" });

            migrationBuilder.CreateIndex(
                name: "IX_document_lines_tenant_id_to_location_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "to_location_id" });

            migrationBuilder.CreateIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "document_id", "pack_id", "condition", "hold_id", "source_line_id" },
                unique: true,
                filter: "NOT removed")
                .Annotation("Npgsql:NullsDistinct", false);

            // Existing rows get their places before the keys below check them.
            migrationBuilder.AddPlaces();

            migrationBuilder.AddForeignKey(
                name: "FK_document_lines_document_lines_tenant_id_source_line_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "source_line_id" },
                principalSchema: "adastok",
                principalTable: "document_lines",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_document_lines_locations_tenant_id_to_location_id",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "to_location_id" },
                principalSchema: "adastok",
                principalTable: "locations",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_documents_locations_tenant_id_place_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "place_id" },
                principalSchema: "adastok",
                principalTable: "locations",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_documents_locations_tenant_id_to_place_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "to_place_id" },
                principalSchema: "adastok",
                principalTable: "locations",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_stock_counts_locations_tenant_id_location_id",
                schema: "adastok",
                table: "stock_counts",
                columns: new[] { "tenant_id", "location_id" },
                principalSchema: "adastok",
                principalTable: "locations",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_document_lines_document_lines_tenant_id_source_line_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropForeignKey(
                name: "FK_document_lines_locations_tenant_id_to_location_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropForeignKey(
                name: "FK_documents_locations_tenant_id_place_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropForeignKey(
                name: "FK_documents_locations_tenant_id_to_place_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropForeignKey(
                name: "FK_stock_counts_locations_tenant_id_location_id",
                schema: "adastok",
                table: "stock_counts");

            migrationBuilder.DropIndex(
                name: "IX_stock_counts_tenant_id_location_id",
                schema: "adastok",
                table: "stock_counts");

            migrationBuilder.DropIndex(
                name: "one_main_place",
                schema: "adastok",
                table: "locations");

            migrationBuilder.DropIndex(
                name: "one_quarantine",
                schema: "adastok",
                table: "locations");

            migrationBuilder.DropCheckConstraint(
                name: "main_is_for_sale",
                schema: "adastok",
                table: "locations");

            migrationBuilder.DropIndex(
                name: "IX_documents_tenant_id_place_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_documents_tenant_id_to_place_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_document_lines_tenant_id_source_line_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropIndex(
                name: "IX_document_lines_tenant_id_to_location_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropColumn(
                name: "location_id",
                schema: "adastok",
                table: "stock_counts");

            migrationBuilder.DropColumn(
                name: "active",
                schema: "adastok",
                table: "locations");

            migrationBuilder.DropColumn(
                name: "is_main",
                schema: "adastok",
                table: "locations");

            migrationBuilder.DropColumn(
                name: "name",
                schema: "adastok",
                table: "locations");

            migrationBuilder.DropColumn(
                name: "place_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "to_place_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "condition",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropColumn(
                name: "source_line_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.DropColumn(
                name: "to_location_id",
                schema: "adastok",
                table: "document_lines");

            migrationBuilder.CreateIndex(
                name: "one_line_per_pack",
                schema: "adastok",
                table: "document_lines",
                columns: new[] { "tenant_id", "document_id", "pack_id", "hold_id" },
                unique: true,
                filter: "NOT removed")
                .Annotation("Npgsql:NullsDistinct", false);
        }
    }
}
