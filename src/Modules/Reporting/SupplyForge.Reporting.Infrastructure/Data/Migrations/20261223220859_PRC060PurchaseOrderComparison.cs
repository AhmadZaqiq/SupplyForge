using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Reporting.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class PRC060PurchaseOrderComparison : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PurchaseOrderComparison",
                schema: "reporting",
                columns: table => new
                {
                    PurchaseOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    ReceivedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    InvoicedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: true),
                    PromisedDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ActualDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    QuotedPrice = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    InvoicedPrice = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PurchaseOrderComparison", x => new { x.PurchaseOrderId, x.ProductId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderComparison_BranchId",
                schema: "reporting",
                table: "PurchaseOrderComparison",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderComparison_ProductId",
                schema: "reporting",
                table: "PurchaseOrderComparison",
                column: "ProductId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PurchaseOrderComparison",
                schema: "reporting");
        }
    }
}
