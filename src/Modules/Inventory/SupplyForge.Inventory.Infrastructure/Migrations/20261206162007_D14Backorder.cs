using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Inventory.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class D14Backorder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Backorder",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SellingBranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    AllocatedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    Priority = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Backorder", x => x.Id);
                    table.CheckConstraint("CK_Backorder_Allocated_Lte_Qty", "[AllocatedQty] <= [Qty]");
                    table.CheckConstraint("CK_Backorder_Allocated_NonNegative", "[AllocatedQty] >= 0");
                    table.CheckConstraint("CK_Backorder_Qty_Positive", "[Qty] > 0");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Backorder_ProductId_WarehouseId_Status_Priority",
                schema: "inventory",
                table: "Backorder",
                columns: new[] { "ProductId", "WarehouseId", "Status", "Priority" });

            migrationBuilder.CreateIndex(
                name: "IX_Backorder_SalesOrderId_Status",
                schema: "inventory",
                table: "Backorder",
                columns: new[] { "SalesOrderId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Backorder_SalesOrderLineId_Status",
                schema: "inventory",
                table: "Backorder",
                columns: new[] { "SalesOrderLineId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Backorder",
                schema: "inventory");
        }
    }
}
