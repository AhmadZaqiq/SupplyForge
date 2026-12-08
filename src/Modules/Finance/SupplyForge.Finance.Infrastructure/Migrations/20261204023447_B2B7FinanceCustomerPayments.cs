using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B2B7FinanceCustomerPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CustomerPayment",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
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
                    table.PrimaryKey("PK_CustomerPayment", x => x.Id);
                    table.CheckConstraint("CK_CustomerPayment_Method_Valid", "[Method] IN ('Cash', 'Check', 'Transfer')");
                    table.CheckConstraint("CK_CustomerPayment_Status_Valid", "[Status] IN ('Recorded', 'Reversed')");
                });

            migrationBuilder.CreateTable(
                name: "CustomerPaymentReversal",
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
                    table.PrimaryKey("PK_CustomerPaymentReversal", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CustomerPaymentReversal_CustomerPayment_OriginalPaymentId",
                        column: x => x.OriginalPaymentId,
                        principalSchema: "finance",
                        principalTable: "CustomerPayment",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CustomerPayment_CustomerId",
                schema: "finance",
                table: "CustomerPayment",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerPayment_IdempotencyKey",
                schema: "finance",
                table: "CustomerPayment",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CustomerPayment_RecordingBranchId",
                schema: "finance",
                table: "CustomerPayment",
                column: "RecordingBranchId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerPayment_Status",
                schema: "finance",
                table: "CustomerPayment",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerPaymentReversal_OriginalPaymentId",
                schema: "finance",
                table: "CustomerPaymentReversal",
                column: "OriginalPaymentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CustomerPaymentReversal",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "CustomerPayment",
                schema: "finance");
        }
    }
}
