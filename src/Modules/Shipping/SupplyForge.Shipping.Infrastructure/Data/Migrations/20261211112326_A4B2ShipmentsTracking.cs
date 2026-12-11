using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Shipping.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class A4B2ShipmentsTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CarrierStatusMapping",
                schema: "shipping",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CarrierCode = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    CarrierStatusCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    CommonStatus = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CarrierStatusMapping", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Shipment",
                schema: "shipping",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DispatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FulfillmentOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CarrierId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    TrackingNumber = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Status = table.Column<int>(type: "int", nullable: false),
                    DispatchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpectedDeliveryDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    EstimatedCost = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    ActualCost = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    BillToCustomer = table.Column<bool>(type: "bit", nullable: false),
                    DeliveredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    DeliveryProofName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    DeliveryProofReference = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    DeliveryFailureReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    NextRetryDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ExceptionReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CancelReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Shipment", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ShipmentLine",
                schema: "shipping",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShipmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShipmentLine", x => x.Id);
                    table.CheckConstraint("CK_ShipmentLine_Qty_Positive", "[Qty] > 0");
                    table.ForeignKey(
                        name: "FK_ShipmentLine_Shipment_ShipmentId",
                        column: x => x.ShipmentId,
                        principalSchema: "shipping",
                        principalTable: "Shipment",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TrackingEvent",
                schema: "shipping",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShipmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Location = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    CarrierCode = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    CarrierStatusCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    MappedStatus = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrackingEvent", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TrackingEvent_Shipment_ShipmentId",
                        column: x => x.ShipmentId,
                        principalSchema: "shipping",
                        principalTable: "Shipment",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CarrierStatusMapping_CarrierCode_CarrierStatusCode",
                schema: "shipping",
                table: "CarrierStatusMapping",
                columns: new[] { "CarrierCode", "CarrierStatusCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Shipment_BranchId",
                schema: "shipping",
                table: "Shipment",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_Shipment_CarrierId",
                schema: "shipping",
                table: "Shipment",
                column: "CarrierId");

            migrationBuilder.CreateIndex(
                name: "IX_Shipment_DispatchId",
                schema: "shipping",
                table: "Shipment",
                column: "DispatchId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Shipment_SalesOrderId",
                schema: "shipping",
                table: "Shipment",
                column: "SalesOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_ShipmentLine_ShipmentId_SalesOrderLineId",
                schema: "shipping",
                table: "ShipmentLine",
                columns: new[] { "ShipmentId", "SalesOrderLineId" });

            migrationBuilder.CreateIndex(
                name: "IX_TrackingEvent_BranchId",
                schema: "shipping",
                table: "TrackingEvent",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_TrackingEvent_ShipmentId_OccurredAt_CarrierCode_CarrierStatusCode",
                schema: "shipping",
                table: "TrackingEvent",
                columns: new[] { "ShipmentId", "OccurredAt", "CarrierCode", "CarrierStatusCode" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CarrierStatusMapping",
                schema: "shipping");

            migrationBuilder.DropTable(
                name: "ShipmentLine",
                schema: "shipping");

            migrationBuilder.DropTable(
                name: "TrackingEvent",
                schema: "shipping");

            migrationBuilder.DropTable(
                name: "Shipment",
                schema: "shipping");
        }
    }
}
