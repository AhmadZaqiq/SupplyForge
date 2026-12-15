using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FIN020DispatchedAtSnapshotTotals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "SalesOrderNetAmount",
                schema: "finance",
                table: "InvoiceGenerationLine",
                type: "decimal(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "SalesOrderQty",
                schema: "finance",
                table: "InvoiceGenerationLine",
                type: "decimal(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "SalesOrderTaxAmount",
                schema: "finance",
                table: "InvoiceGenerationLine",
                type: "decimal(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "SalesOrderTotalAmount",
                schema: "finance",
                table: "InvoiceGenerationLine",
                type: "decimal(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DispatchedAt",
                schema: "finance",
                table: "InvoiceGeneration",
                type: "datetimeoffset",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SalesOrderNetAmount",
                schema: "finance",
                table: "InvoiceGenerationLine");

            migrationBuilder.DropColumn(
                name: "SalesOrderQty",
                schema: "finance",
                table: "InvoiceGenerationLine");

            migrationBuilder.DropColumn(
                name: "SalesOrderTaxAmount",
                schema: "finance",
                table: "InvoiceGenerationLine");

            migrationBuilder.DropColumn(
                name: "SalesOrderTotalAmount",
                schema: "finance",
                table: "InvoiceGenerationLine");

            migrationBuilder.DropColumn(
                name: "DispatchedAt",
                schema: "finance",
                table: "InvoiceGeneration");
        }
    }
}
