using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Inventory.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class D14Reservation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "Reserved",
                schema: "inventory",
                table: "StockBalance",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateTable(
                name: "Reservation",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SellingBranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    Priority = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Reservation", x => x.Id);
                    table.CheckConstraint("CK_Reservation_Qty_Positive", "[Qty] > 0");
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockBalance_Reserved_Lte_OnHand",
                schema: "inventory",
                table: "StockBalance",
                sql: "[Reserved] <= [OnHand]");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StockBalance_Reserved_NonNegative",
                schema: "inventory",
                table: "StockBalance",
                sql: "[Reserved] >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_Reservation_ProductId_WarehouseId_Status_Priority",
                schema: "inventory",
                table: "Reservation",
                columns: new[] { "ProductId", "WarehouseId", "Status", "Priority" });

            migrationBuilder.CreateIndex(
                name: "IX_Reservation_SalesOrderId_Status",
                schema: "inventory",
                table: "Reservation",
                columns: new[] { "SalesOrderId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Reservation_SalesOrderLineId_Status",
                schema: "inventory",
                table: "Reservation",
                columns: new[] { "SalesOrderLineId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Reservation",
                schema: "inventory");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockBalance_Reserved_Lte_OnHand",
                schema: "inventory",
                table: "StockBalance");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StockBalance_Reserved_NonNegative",
                schema: "inventory",
                table: "StockBalance");

            migrationBuilder.DropColumn(
                name: "Reserved",
                schema: "inventory",
                table: "StockBalance");
        }
    }
}
