using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class FasterReading : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_postings_tenant_id_posted_at",
                schema: "adastok",
                table: "postings",
                columns: new[] { "tenant_id", "posted_at" });

            migrationBuilder.RewritePolicies();
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_postings_tenant_id_posted_at",
                schema: "adastok",
                table: "postings");
        }
    }
}
