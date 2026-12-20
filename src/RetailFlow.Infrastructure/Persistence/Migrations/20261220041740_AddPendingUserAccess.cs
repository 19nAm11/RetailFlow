using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPendingUserAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pending_user_access",
                schema: "retailflow",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_pending_user_access", x => x.user_id);
                    table.ForeignKey(
                        name: "fk_pending_user_access_users",
                        column: x => x.user_id,
                        principalSchema: "retailflow",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Older binaries do not recognize pending users. Never silently approve them on downgrade.
            migrationBuilder.Sql("""
                LOCK TABLE retailflow.pending_user_access IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM retailflow.pending_user_access) THEN
                        RAISE EXCEPTION 'Resolve pending access before downgrading RetailFlow.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "pending_user_access",
                schema: "retailflow");
        }
    }
}
