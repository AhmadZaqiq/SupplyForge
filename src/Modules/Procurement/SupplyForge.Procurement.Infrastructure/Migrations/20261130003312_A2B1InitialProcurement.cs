using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Procurement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class A2B1InitialProcurement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "procurement");

            migrationBuilder.CreateTable(
                name: "PurchaseRequisition",
                schema: "procurement",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequisitionNumber = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    Justification = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    DestinationWarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PurchaseRequisition", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RequisitionLine",
                schema: "procurement",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PurchaseRequisitionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Unit = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    NeededBy = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RequisitionLine", x => x.Id);
                    table.CheckConstraint("CK_RequisitionLine_Qty_Positive", "[Qty] > 0");
                    table.ForeignKey(
                        name: "FK_RequisitionLine_PurchaseRequisition_PurchaseRequisitionId",
                        column: x => x.PurchaseRequisitionId,
                        principalSchema: "procurement",
                        principalTable: "PurchaseRequisition",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseRequisition_BranchId_Status",
                schema: "procurement",
                table: "PurchaseRequisition",
                columns: new[] { "BranchId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseRequisition_RequisitionNumber",
                schema: "procurement",
                table: "PurchaseRequisition",
                column: "RequisitionNumber",
                unique: true,
                filter: "[RequisitionNumber] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RequisitionLine_PurchaseRequisitionId",
                schema: "procurement",
                table: "RequisitionLine",
                column: "PurchaseRequisitionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RequisitionLine",
                schema: "procurement");

            migrationBuilder.DropTable(
                name: "PurchaseRequisition",
                schema: "procurement");
        }
    }
}
