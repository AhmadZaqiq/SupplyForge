using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Reporting.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B3InitialReporting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "reporting");

            migrationBuilder.CreateTable(
                name: "ExecutiveDashboard",
                schema: "reporting",
                columns: table => new
                {
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StockValue = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    FailureCount = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExecutiveDashboard", x => x.BranchId);
                });

            migrationBuilder.CreateTable(
                name: "InvoiceGenerationSummary",
                schema: "reporting",
                columns: table => new
                {
                    DispatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    FailureCount = table.Column<int>(type: "int", nullable: false),
                    LastAttemptNumber = table.Column<int>(type: "int", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvoiceGenerationSummary", x => x.DispatchId);
                });

            migrationBuilder.CreateTable(
                name: "ReportMetadata",
                schema: "reporting",
                columns: table => new
                {
                    ReportName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    LastUpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportMetadata", x => x.ReportName);
                });

            migrationBuilder.CreateTable(
                name: "StockLevel",
                schema: "reporting",
                columns: table => new
                {
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OnHand = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    Reserved = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    AvgCost = table.Column<decimal>(type: "decimal(18,8)", precision: 18, scale: 8, nullable: false),
                    StockValue = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    StockBalanceVersion = table.Column<int>(type: "int", nullable: false),
                    ProductCostVersion = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockLevel", x => new { x.ProductId, x.WarehouseId, x.LocationId });
                });

            migrationBuilder.CreateTable(
                name: "StockMovementHistory",
                schema: "reporting",
                columns: table => new
                {
                    MovementId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MovementType = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", precision: 18, scale: 4, nullable: false),
                    UnitCost = table.Column<decimal>(type: "decimal(18,8)", precision: 18, scale: 8, nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    SourceDocumentType = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    SourceDocumentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockMovementHistory", x => x.MovementId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StockMovementHistory_OccurredAt",
                schema: "reporting",
                table: "StockMovementHistory",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovementHistory_WarehouseId_OccurredAt",
                schema: "reporting",
                table: "StockMovementHistory",
                columns: new[] { "WarehouseId", "OccurredAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ExecutiveDashboard",
                schema: "reporting");

            migrationBuilder.DropTable(
                name: "InvoiceGenerationSummary",
                schema: "reporting");

            migrationBuilder.DropTable(
                name: "ReportMetadata",
                schema: "reporting");

            migrationBuilder.DropTable(
                name: "StockLevel",
                schema: "reporting");

            migrationBuilder.DropTable(
                name: "StockMovementHistory",
                schema: "reporting");
        }
    }
}
