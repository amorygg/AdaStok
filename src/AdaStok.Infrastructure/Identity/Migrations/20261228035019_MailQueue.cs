using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdaStok.Infrastructure.Identity.Migrations
{
    /// <inheritdoc />
    public partial class MailQueue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "outgoing_mail",
                schema: "identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    @sealed = table.Column<string>(name: "sealed", type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    next_try_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    tries = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outgoing_mail", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_outgoing_mail_next_try_at",
                schema: "identity",
                table: "outgoing_mail",
                column: "next_try_at");

            migrationBuilder.Sql("GRANT SELECT, INSERT, DELETE ON identity.outgoing_mail TO adastok_app; GRANT UPDATE (tries, next_try_at) ON identity.outgoing_mail TO adastok_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "outgoing_mail",
                schema: "identity");
        }
    }
}
