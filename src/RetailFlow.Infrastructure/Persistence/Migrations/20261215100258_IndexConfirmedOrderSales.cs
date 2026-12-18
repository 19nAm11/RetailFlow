using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IndexConfirmedOrderSales : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_orders_store_confirmed_sales",
                schema: "retailflow",
                table: "orders",
                columns: new[] { "store_id", "closed_at" },
                filter: "status = 'confirmed'")
                .Annotation("Npgsql:IndexInclude", new[] { "total_amount" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_orders_store_confirmed_sales",
                schema: "retailflow",
                table: "orders");
        }
    }
}
