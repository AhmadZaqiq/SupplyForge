using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B2B3FinanceCreditNotes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CreditNote",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SupplierId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    NoteNumber = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    NoteDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Type = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    SupplierInvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CreditNote", x => x.Id);
                    table.CheckConstraint("CK_CreditNote_Status_Valid", "[Status] IN ('Draft', 'Issued', 'Applied', 'Voided')");
                    table.CheckConstraint("CK_CreditNote_Type_Valid", "[Type] IN ('Credit', 'Debit')");
                });

            migrationBuilder.CreateTable(
                name: "CreditNoteLine",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreditNoteId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Qty = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    UnitPrice = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Discount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Tax = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    LineTotal = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    SupplierInvoiceLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CreditNoteLine", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CreditNoteLine_CreditNote_CreditNoteId",
                        column: x => x.CreditNoteId,
                        principalSchema: "finance",
                        principalTable: "CreditNote",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CreditNote_BranchId",
                schema: "finance",
                table: "CreditNote",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_CreditNote_Status",
                schema: "finance",
                table: "CreditNote",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_CreditNote_SupplierId",
                schema: "finance",
                table: "CreditNote",
                column: "SupplierId");

            migrationBuilder.CreateIndex(
                name: "IX_CreditNote_SupplierId_NoteNumber",
                schema: "finance",
                table: "CreditNote",
                columns: new[] { "SupplierId", "NoteNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CreditNote_SupplierInvoiceId",
                schema: "finance",
                table: "CreditNote",
                column: "SupplierInvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_CreditNoteLine_CreditNoteId",
                schema: "finance",
                table: "CreditNoteLine",
                column: "CreditNoteId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CreditNoteLine",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "CreditNote",
                schema: "finance");
        }
    }
}
