using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Procurement.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class A2B7PurchaseOrderLineTolerancePercent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "TolerancePercent",
                schema: "procurement",
                table: "PurchaseOrderLine",
                type: "decimal(18,2)",
                nullable: false,
                defaultValue: 0m);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TolerancePercent",
                schema: "procurement",
                table: "PurchaseOrderLine");
        }
    }
}
