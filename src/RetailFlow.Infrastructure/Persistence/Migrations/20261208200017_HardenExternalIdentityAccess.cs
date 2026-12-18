using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HardenExternalIdentityAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "identity_subject",
                schema: "retailflow",
                table: "users",
                type: "character varying(255)",
                maxLength: 255,
                nullable: false,
                collation: "C",
                oldClrType: typeof(string),
                oldType: "character varying(255)",
                oldMaxLength: 255);

            migrationBuilder.AlterColumn<string>(
                name: "identity_issuer",
                schema: "retailflow",
                table: "users",
                type: "character varying(512)",
                maxLength: 512,
                nullable: false,
                collation: "C",
                oldClrType: typeof(string),
                oldType: "character varying(512)",
                oldMaxLength: 512);

            migrationBuilder.AlterColumn<string>(
                name: "role",
                schema: "retailflow",
                table: "store_memberships",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                collation: "C",
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16);

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_disabled_at",
                schema: "retailflow",
                table: "users",
                sql: "disabled_at IS NULL OR disabled_at >= created_at");

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_identity_issuer",
                schema: "retailflow",
                table: "users",
                sql: "identity_issuer ~ '[^[:space:]]'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_identity_subject",
                schema: "retailflow",
                table: "users",
                sql: "identity_subject ~ '[^[:space:]]'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_users_disabled_at",
                schema: "retailflow",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "ck_users_identity_issuer",
                schema: "retailflow",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "ck_users_identity_subject",
                schema: "retailflow",
                table: "users");

            migrationBuilder.AlterColumn<string>(
                name: "identity_subject",
                schema: "retailflow",
                table: "users",
                type: "character varying(255)",
                maxLength: 255,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(255)",
                oldMaxLength: 255,
                oldCollation: "C");

            migrationBuilder.AlterColumn<string>(
                name: "identity_issuer",
                schema: "retailflow",
                table: "users",
                type: "character varying(512)",
                maxLength: 512,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(512)",
                oldMaxLength: 512,
                oldCollation: "C");

            migrationBuilder.AlterColumn<string>(
                name: "role",
                schema: "retailflow",
                table: "store_memberships",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16,
                oldCollation: "C");
        }
    }
}
