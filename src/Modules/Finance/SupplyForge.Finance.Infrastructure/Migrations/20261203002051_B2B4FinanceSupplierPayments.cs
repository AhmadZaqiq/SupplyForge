using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B2B4FinanceSupplierPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SupplierPayment",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SupplierId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PaymentDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Method = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    Reference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    RecordingBranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    UnallocatedAmount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    ReversedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ReversedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    ReversalReason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupplierPayment", x => x.Id);
                    table.CheckConstraint("CK_SupplierPayment_Method_Valid", "[Method] IN ('Cash', 'Check', 'Transfer')");
                    table.CheckConstraint("CK_SupplierPayment_Status_Valid", "[Status] IN ('Recorded', 'PartiallyAllocated', 'FullyAllocated', 'Reversed')");
                });

            migrationBuilder.CreateTable(
                name: "SupplierPaymentAllocation",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SupplierInvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    AllocatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupplierPaymentAllocation", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SupplierPaymentAllocation_SupplierInvoice_SupplierInvoiceId",
                        column: x => x.SupplierInvoiceId,
                        principalSchema: "finance",
                        principalTable: "SupplierInvoice",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SupplierPaymentAllocation_SupplierPayment_PaymentId",
                        column: x => x.PaymentId,
                        principalSchema: "finance",
                        principalTable: "SupplierPayment",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SupplierPaymentReversal",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OriginalPaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReversalReason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    ReversedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ReversedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupplierPaymentReversal", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SupplierPaymentReversal_SupplierPayment_OriginalPaymentId",
                        column: x => x.OriginalPaymentId,
                        principalSchema: "finance",
                        principalTable: "SupplierPayment",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SupplierPayment_IdempotencyKey",
                schema: "finance",
                table: "SupplierPayment",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SupplierPayment_RecordingBranchId",
                schema: "finance",
                table: "SupplierPayment",
                column: "RecordingBranchId");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierPayment_Status",
                schema: "finance",
                table: "SupplierPayment",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierPayment_SupplierId",
                schema: "finance",
                table: "SupplierPayment",
                column: "SupplierId");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierPaymentAllocation_PaymentId",
                schema: "finance",
                table: "SupplierPaymentAllocation",
                column: "PaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierPaymentAllocation_SupplierInvoiceId",
                schema: "finance",
                table: "SupplierPaymentAllocation",
                column: "SupplierInvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierPaymentReversal_OriginalPaymentId",
                schema: "finance",
                table: "SupplierPaymentReversal",
                column: "OriginalPaymentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SupplierPaymentAllocation",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "SupplierPaymentReversal",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "SupplierPayment",
                schema: "finance");
        }
    }
}
