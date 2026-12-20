using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Inbound.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class A2B6InboundGoodsReceiptLineIsMatched : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "inbound");

            migrationBuilder.CreateTable(
                name: "ExpectedDelivery",
                schema: "inbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PurchaseOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    ExpectedDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SupplierId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExpectedDelivery", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GoodsReceipt",
                schema: "inbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReceiptNumber = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    ExpectedDeliveryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SupplierId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DeliveryNote = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Carrier = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    DeliveredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GoodsReceipt", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExpectedDeliveryLine",
                schema: "inbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ExpectedDeliveryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ExpectedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    ReceivedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Unit = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExpectedDeliveryLine", x => x.Id);
                    table.CheckConstraint("CK_ExpectedDeliveryLine_ExpectedQty_Positive", "[ExpectedQty] > 0");
                    table.CheckConstraint("CK_ExpectedDeliveryLine_ReceivedQty_NonNegative", "[ReceivedQty] >= 0");
                    table.ForeignKey(
                        name: "FK_ExpectedDeliveryLine_ExpectedDelivery_ExpectedDeliveryId",
                        column: x => x.ExpectedDeliveryId,
                        principalSchema: "inbound",
                        principalTable: "ExpectedDelivery",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "GoodsReceiptLine",
                schema: "inbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GoodsReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PurchaseOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IsMatched = table.Column<bool>(type: "bit", nullable: false),
                    ReceivedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    RejectedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    AcceptedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    InspectedQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    PutawayQty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    IsPutawayComplete = table.Column<bool>(type: "bit", nullable: false),
                    PutawayLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Unit = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    LotNumber = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    ExpiryDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SerialNumber = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Condition = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    LocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UnitCost = table.Column<decimal>(type: "decimal(18,8)", precision: 18, scale: 8, nullable: false),
                    RowVersion = table.Column<byte[]>(type: "varbinary(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GoodsReceiptLine", x => x.Id);
                    table.CheckConstraint("CK_GoodsReceiptLine_AcceptedQty_NonNegative", "[AcceptedQty] >= 0");
                    table.CheckConstraint("CK_GoodsReceiptLine_InspectedQty_Equals_AcceptedPlusRejected", "[InspectedQty] = [AcceptedQty] + [RejectedQty]");
                    table.CheckConstraint("CK_GoodsReceiptLine_InspectedQty_NonNegative", "[InspectedQty] >= 0");
                    table.CheckConstraint("CK_GoodsReceiptLine_InspectedQty_NotExceedReceived", "[InspectedQty] <= [ReceivedQty]");
                    table.CheckConstraint("CK_GoodsReceiptLine_PutawayQty_NonNegative", "[PutawayQty] >= 0");
                    table.CheckConstraint("CK_GoodsReceiptLine_ReceivedQty_Positive", "[ReceivedQty] > 0");
                    table.CheckConstraint("CK_GoodsReceiptLine_RejectedQty_NonNegative", "[RejectedQty] >= 0");
                    table.CheckConstraint("CK_GoodsReceiptLine_UnitCost_NonNegative", "[UnitCost] >= 0");
                    table.ForeignKey(
                        name: "FK_GoodsReceiptLine_GoodsReceipt_GoodsReceiptId",
                        column: x => x.GoodsReceiptId,
                        principalSchema: "inbound",
                        principalTable: "GoodsReceipt",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "InspectionSession",
                schema: "inbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GoodsReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InspectorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InspectionSession", x => x.Id);
                    table.ForeignKey(
                        name: "FK_InspectionSession_GoodsReceipt_GoodsReceiptId",
                        column: x => x.GoodsReceiptId,
                        principalSchema: "inbound",
                        principalTable: "GoodsReceipt",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "InspectionLine",
                schema: "inbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InspectionSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GoodsReceiptLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AcceptedQtyDelta = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    RejectedQtyDelta = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    InspectedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InspectionLine", x => x.Id);
                    table.CheckConstraint("CK_InspectionLine_AcceptedQtyDelta_NonNegative", "[AcceptedQtyDelta] >= 0");
                    table.CheckConstraint("CK_InspectionLine_RejectedQtyDelta_NonNegative", "[RejectedQtyDelta] >= 0");
                    table.ForeignKey(
                        name: "FK_InspectionLine_InspectionSession_InspectionSessionId",
                        column: x => x.InspectionSessionId,
                        principalSchema: "inbound",
                        principalTable: "InspectionSession",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ExpectedDelivery_BranchId_Status",
                schema: "inbound",
                table: "ExpectedDelivery",
                columns: new[] { "BranchId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_ExpectedDeliveryLine_ExpectedDeliveryId",
                schema: "inbound",
                table: "ExpectedDeliveryLine",
                column: "ExpectedDeliveryId");

            migrationBuilder.CreateIndex(
                name: "IX_GoodsReceipt_BranchId_Status",
                schema: "inbound",
                table: "GoodsReceipt",
                columns: new[] { "BranchId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_GoodsReceipt_WarehouseId_Status",
                schema: "inbound",
                table: "GoodsReceipt",
                columns: new[] { "WarehouseId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_GoodsReceiptLine_GoodsReceiptId",
                schema: "inbound",
                table: "GoodsReceiptLine",
                column: "GoodsReceiptId");

            migrationBuilder.CreateIndex(
                name: "IX_GoodsReceiptLine_PurchaseOrderId_ProductId",
                schema: "inbound",
                table: "GoodsReceiptLine",
                columns: new[] { "PurchaseOrderId", "ProductId" });

            migrationBuilder.CreateIndex(
                name: "IX_InspectionLine_GoodsReceiptLineId",
                schema: "inbound",
                table: "InspectionLine",
                column: "GoodsReceiptLineId");

            migrationBuilder.CreateIndex(
                name: "IX_InspectionLine_InspectionSessionId",
                schema: "inbound",
                table: "InspectionLine",
                column: "InspectionSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_InspectionSession_GoodsReceiptId",
                schema: "inbound",
                table: "InspectionSession",
                column: "GoodsReceiptId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ExpectedDeliveryLine",
                schema: "inbound");

            migrationBuilder.DropTable(
                name: "GoodsReceiptLine",
                schema: "inbound");

            migrationBuilder.DropTable(
                name: "InspectionLine",
                schema: "inbound");

            migrationBuilder.DropTable(
                name: "ExpectedDelivery",
                schema: "inbound");

            migrationBuilder.DropTable(
                name: "InspectionSession",
                schema: "inbound");

            migrationBuilder.DropTable(
                name: "GoodsReceipt",
                schema: "inbound");
        }
    }
}
