using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Inbound.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class A2B10InboundDiscrepancies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Discrepancy",
                schema: "inbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GoodsReceiptLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DiscrepancyType = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Evidence = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    DiscoveredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    DiscoveredByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ResolutionReason = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Discrepancy", x => x.Id);
                    table.CheckConstraint("CK_Discrepancy_Quantity_Positive", "[Quantity] > 0");
                    table.CheckConstraint("CK_Discrepancy_Type_Valid", "[DiscrepancyType] IN ('shortage', 'excess', 'wrong_item', 'damage', 'missing_docs')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Discrepancy_BranchId",
                schema: "inbound",
                table: "Discrepancy",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_Discrepancy_GoodsReceiptLineId",
                schema: "inbound",
                table: "Discrepancy",
                column: "GoodsReceiptLineId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Discrepancy",
                schema: "inbound");
        }
    }
}
