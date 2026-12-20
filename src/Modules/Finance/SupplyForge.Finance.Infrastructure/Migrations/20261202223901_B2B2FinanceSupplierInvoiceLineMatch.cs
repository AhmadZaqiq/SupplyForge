using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B2B2FinanceSupplierInvoiceLineMatch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsPriceMatch",
                schema: "finance",
                table: "SupplierInvoiceLine",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsQtyMatch",
                schema: "finance",
                table: "SupplierInvoiceLine",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "MatchReason",
                schema: "finance",
                table: "SupplierInvoiceLine",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MatchStatus",
                schema: "finance",
                table: "SupplierInvoiceLine",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<Guid>(
                name: "PoLineId",
                schema: "finance",
                table: "SupplierInvoiceLine",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReceiptLineId",
                schema: "finance",
                table: "SupplierInvoiceLine",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Status",
                schema: "finance",
                table: "SupplierInvoice",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "int");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsPriceMatch",
                schema: "finance",
                table: "SupplierInvoiceLine");

            migrationBuilder.DropColumn(
                name: "IsQtyMatch",
                schema: "finance",
                table: "SupplierInvoiceLine");

            migrationBuilder.DropColumn(
                name: "MatchReason",
                schema: "finance",
                table: "SupplierInvoiceLine");

            migrationBuilder.DropColumn(
                name: "MatchStatus",
                schema: "finance",
                table: "SupplierInvoiceLine");

            migrationBuilder.DropColumn(
                name: "PoLineId",
                schema: "finance",
                table: "SupplierInvoiceLine");

            migrationBuilder.DropColumn(
                name: "ReceiptLineId",
                schema: "finance",
                table: "SupplierInvoiceLine");

            migrationBuilder.AlterColumn<int>(
                name: "Status",
                schema: "finance",
                table: "SupplierInvoice",
                type: "int",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(20)",
                oldMaxLength: 20);
        }
    }
}
