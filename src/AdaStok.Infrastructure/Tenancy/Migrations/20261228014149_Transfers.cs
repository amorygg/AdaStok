using System;
using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class Transfers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "to_site_id",
                schema: "adastok",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_documents_tenant_id_to_site_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "to_site_id" });

            migrationBuilder.AddForeignKey(
                name: "FK_documents_branches_tenant_id_to_site_id",
                schema: "adastok",
                table: "documents",
                columns: new[] { "tenant_id", "to_site_id" },
                principalSchema: "adastok",
                principalTable: "branches",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.CheckMovesInPairs("'move', 'transfer', 'arrival', 'rehold', 'restock'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_documents_branches_tenant_id_to_site_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_documents_tenant_id_to_site_id",
                schema: "adastok",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "to_site_id",
                schema: "adastok",
                table: "documents");
        }
    }
}
