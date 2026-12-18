using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProductCatalogDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "currency",
                schema: "retailflow",
                table: "products",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "description",
                schema: "retailflow",
                table: "products",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "is_active",
                schema: "retailflow",
                table: "products",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "unit_price",
                schema: "retailflow",
                table: "products",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "updated_at",
                schema: "retailflow",
                table: "products",
                type: "timestamp with time zone",
                nullable: true);

            // Existing products have no known price and must be reviewed before activation.
            migrationBuilder.Sql("""
                UPDATE retailflow.products
                SET currency = 'USD', is_active = FALSE, unit_price = 0, updated_at = created_at;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "currency",
                schema: "retailflow",
                table: "products",
                type: "character varying(3)",
                maxLength: 3,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(3)",
                oldMaxLength: 3,
                oldNullable: true);

            migrationBuilder.AlterColumn<bool>(
                name: "is_active",
                schema: "retailflow",
                table: "products",
                type: "boolean",
                nullable: false,
                oldClrType: typeof(bool),
                oldType: "boolean",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "unit_price",
                schema: "retailflow",
                table: "products",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric",
                oldNullable: true);

            migrationBuilder.AlterColumn<DateTime>(
                name: "updated_at",
                schema: "retailflow",
                table: "products",
                type: "timestamp with time zone",
                nullable: false,
                oldClrType: typeof(DateTime),
                oldType: "timestamp with time zone",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_products_audit_order",
                schema: "retailflow",
                table: "products",
                sql: "updated_at >= created_at");

            migrationBuilder.AddCheckConstraint(
                name: "ck_products_currency_usd",
                schema: "retailflow",
                table: "products",
                sql: "currency COLLATE \"C\" = 'USD'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_products_unit_price_valid",
                schema: "retailflow",
                table: "products",
                sql: "unit_price BETWEEN 0 AND 9999999999.99 AND unit_price = trunc(unit_price, 2)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_products_audit_order",
                schema: "retailflow",
                table: "products");

            migrationBuilder.DropCheckConstraint(
                name: "ck_products_currency_usd",
                schema: "retailflow",
                table: "products");

            migrationBuilder.DropCheckConstraint(
                name: "ck_products_unit_price_valid",
                schema: "retailflow",
                table: "products");

            migrationBuilder.DropColumn(
                name: "currency",
                schema: "retailflow",
                table: "products");

            migrationBuilder.DropColumn(
                name: "description",
                schema: "retailflow",
                table: "products");

            migrationBuilder.DropColumn(
                name: "is_active",
                schema: "retailflow",
                table: "products");

            migrationBuilder.DropColumn(
                name: "unit_price",
                schema: "retailflow",
                table: "products");

            migrationBuilder.DropColumn(
                name: "updated_at",
                schema: "retailflow",
                table: "products");
        }
    }
}
