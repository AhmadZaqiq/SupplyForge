using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FIN020CustomerInvoiceSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CustomerInvoice",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InvoiceNumber = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    DispatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InvoiceDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    DueDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Subtotal = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    TaxAmount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    ShippingAmount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    TotalAmount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerInvoice", x => x.Id);
                    table.CheckConstraint("CK_CustomerInvoice_Status_Valid", "[Status] IN ('Draft', 'Issued', 'PartiallyPaid', 'Paid', 'Void')");
                });

            migrationBuilder.CreateTable(
                name: "InvoiceGenerationLine",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InvoiceGenerationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    UnitPrice = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Discount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    TaxRate = table.Column<decimal>(type: "decimal(18,6)", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvoiceGenerationLine", x => x.Id);
                    table.ForeignKey(
                        name: "FK_InvoiceGenerationLine_InvoiceGeneration_InvoiceGenerationId",
                        column: x => x.InvoiceGenerationId,
                        principalSchema: "finance",
                        principalTable: "InvoiceGeneration",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CustomerInvoiceLine",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    UnitPrice = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Discount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    TaxRate = table.Column<decimal>(type: "decimal(18,6)", nullable: false),
                    NetAmount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    TaxAmount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    TotalAmount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerInvoiceLine", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CustomerInvoiceLine_CustomerInvoice_InvoiceId",
                        column: x => x.InvoiceId,
                        principalSchema: "finance",
                        principalTable: "CustomerInvoice",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CustomerPaymentAllocation",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerInvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RecordingBranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InvoiceBranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    AllocatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerPaymentAllocation", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CustomerPaymentAllocation_CustomerInvoice_CustomerInvoiceId",
                        column: x => x.CustomerInvoiceId,
                        principalSchema: "finance",
                        principalTable: "CustomerInvoice",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerPaymentAllocation_CustomerPayment_PaymentId",
                        column: x => x.PaymentId,
                        principalSchema: "finance",
                        principalTable: "CustomerPayment",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_InvoiceGeneration_Succeeded_HasInvoice",
                schema: "finance",
                table: "InvoiceGeneration",
                sql: "[Status] <> 'Succeeded' OR [CustomerInvoiceId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerInvoice_BranchId",
                schema: "finance",
                table: "CustomerInvoice",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerInvoice_DispatchId",
                schema: "finance",
                table: "CustomerInvoice",
                column: "DispatchId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CustomerInvoice_InvoiceNumber",
                schema: "finance",
                table: "CustomerInvoice",
                column: "InvoiceNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CustomerInvoice_SalesOrderId",
                schema: "finance",
                table: "CustomerInvoice",
                column: "SalesOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerInvoice_Status",
                schema: "finance",
                table: "CustomerInvoice",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerInvoiceLine_InvoiceId",
                schema: "finance",
                table: "CustomerInvoiceLine",
                column: "InvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerPaymentAllocation_CustomerInvoiceId",
                schema: "finance",
                table: "CustomerPaymentAllocation",
                column: "CustomerInvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerPaymentAllocation_PaymentId",
                schema: "finance",
                table: "CustomerPaymentAllocation",
                column: "PaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceGenerationLine_InvoiceGenerationId",
                schema: "finance",
                table: "InvoiceGenerationLine",
                column: "InvoiceGenerationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CustomerInvoiceLine",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "CustomerPaymentAllocation",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "InvoiceGenerationLine",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "CustomerInvoice",
                schema: "finance");

            migrationBuilder.DropCheckConstraint(
                name: "CK_InvoiceGeneration_Succeeded_HasInvoice",
                schema: "finance",
                table: "InvoiceGeneration");
        }
    }
}
