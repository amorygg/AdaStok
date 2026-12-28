using AdaStok.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Tenancy.Migrations
{
    /// <inheritdoc />
    public partial class Pausing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "status_known",
                schema: "adastok",
                table: "businesses");

            migrationBuilder.AddCheckConstraint(
                name: "status_known",
                schema: "adastok",
                table: "businesses",
                sql: "status IN ('setup','active','paused','suspended','closed')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "status_known",
                schema: "adastok",
                table: "businesses");

            migrationBuilder.AddCheckConstraint(
                name: "status_known",
                schema: "adastok",
                table: "businesses",
                sql: "status IN ('setup','active','suspended','closed')");
        }
    }
}
