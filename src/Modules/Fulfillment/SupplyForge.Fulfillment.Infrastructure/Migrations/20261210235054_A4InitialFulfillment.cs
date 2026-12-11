using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Fulfillment.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class A4InitialFulfillment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "fulfillment");

            migrationBuilder.CreateTable(
                name: "FulfillmentOrder",
                schema: "fulfillment",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    RequestedDelivery = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    AssignedUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FulfillmentOrder", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Dispatch",
                schema: "fulfillment",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FulfillmentOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CarrierId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    TrackingNumber = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    DispatchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    DispatchedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dispatch", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Dispatch_FulfillmentOrder_FulfillmentOrderId",
                        column: x => x.FulfillmentOrderId,
                        principalSchema: "fulfillment",
                        principalTable: "FulfillmentOrder",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FulfillmentLine",
                schema: "fulfillment",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FulfillmentOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LocationCode = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    QtyReserved = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    QtyPicked = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    QtyShort = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    ShortReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FulfillmentLine", x => x.Id);
                    table.CheckConstraint("CK_FulfillmentLine_QtyPicked_NonNegative", "[QtyPicked] >= 0");
                    table.CheckConstraint("CK_FulfillmentLine_QtyReserved_Positive", "[QtyReserved] > 0");
                    table.CheckConstraint("CK_FulfillmentLine_QtyShort_NonNegative", "[QtyShort] >= 0");
                    table.ForeignKey(
                        name: "FK_FulfillmentLine_FulfillmentOrder_FulfillmentOrderId",
                        column: x => x.FulfillmentOrderId,
                        principalSchema: "fulfillment",
                        principalTable: "FulfillmentOrder",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Package",
                schema: "fulfillment",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FulfillmentOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    WeightKg = table.Column<decimal>(type: "decimal(18,3)", precision: 18, scale: 3, nullable: true),
                    LengthCm = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    WidthCm = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    HeightCm = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Package", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Package_FulfillmentOrder_FulfillmentOrderId",
                        column: x => x.FulfillmentOrderId,
                        principalSchema: "fulfillment",
                        principalTable: "FulfillmentOrder",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DispatchLine",
                schema: "fulfillment",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DispatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DispatchLine", x => x.Id);
                    table.CheckConstraint("CK_DispatchLine_Qty_Positive", "[Qty] > 0");
                    table.ForeignKey(
                        name: "FK_DispatchLine_Dispatch_DispatchId",
                        column: x => x.DispatchId,
                        principalSchema: "fulfillment",
                        principalTable: "Dispatch",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PackageLine",
                schema: "fulfillment",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PackageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PackageLine", x => x.Id);
                    table.CheckConstraint("CK_PackageLine_Qty_Positive", "[Qty] > 0");
                    table.ForeignKey(
                        name: "FK_PackageLine_Package_PackageId",
                        column: x => x.PackageId,
                        principalSchema: "fulfillment",
                        principalTable: "Package",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Dispatch_BranchId",
                schema: "fulfillment",
                table: "Dispatch",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_Dispatch_FulfillmentOrderId",
                schema: "fulfillment",
                table: "Dispatch",
                column: "FulfillmentOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_Dispatch_SalesOrderId",
                schema: "fulfillment",
                table: "Dispatch",
                column: "SalesOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_DispatchLine_DispatchId_SalesOrderLineId",
                schema: "fulfillment",
                table: "DispatchLine",
                columns: new[] { "DispatchId", "SalesOrderLineId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DispatchLine_SalesOrderLineId",
                schema: "fulfillment",
                table: "DispatchLine",
                column: "SalesOrderLineId");

            migrationBuilder.CreateIndex(
                name: "IX_FulfillmentLine_FulfillmentOrderId_SalesOrderLineId",
                schema: "fulfillment",
                table: "FulfillmentLine",
                columns: new[] { "FulfillmentOrderId", "SalesOrderLineId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FulfillmentLine_SalesOrderLineId",
                schema: "fulfillment",
                table: "FulfillmentLine",
                column: "SalesOrderLineId");

            migrationBuilder.CreateIndex(
                name: "IX_FulfillmentOrder_BranchId_Status",
                schema: "fulfillment",
                table: "FulfillmentOrder",
                columns: new[] { "BranchId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_FulfillmentOrder_RequestedDelivery",
                schema: "fulfillment",
                table: "FulfillmentOrder",
                column: "RequestedDelivery");

            migrationBuilder.CreateIndex(
                name: "IX_FulfillmentOrder_SalesOrderId_WarehouseId",
                schema: "fulfillment",
                table: "FulfillmentOrder",
                columns: new[] { "SalesOrderId", "WarehouseId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Package_BranchId",
                schema: "fulfillment",
                table: "Package",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_Package_FulfillmentOrderId_Code",
                schema: "fulfillment",
                table: "Package",
                columns: new[] { "FulfillmentOrderId", "Code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PackageLine_PackageId_SalesOrderLineId",
                schema: "fulfillment",
                table: "PackageLine",
                columns: new[] { "PackageId", "SalesOrderLineId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DispatchLine",
                schema: "fulfillment");

            migrationBuilder.DropTable(
                name: "FulfillmentLine",
                schema: "fulfillment");

            migrationBuilder.DropTable(
                name: "PackageLine",
                schema: "fulfillment");

            migrationBuilder.DropTable(
                name: "Dispatch",
                schema: "fulfillment");

            migrationBuilder.DropTable(
                name: "Package",
                schema: "fulfillment");

            migrationBuilder.DropTable(
                name: "FulfillmentOrder",
                schema: "fulfillment");
        }
    }
}
