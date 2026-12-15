using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FIN025CustomerCreditNote : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CustomerCreditNote",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    NoteNumber = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    NoteDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    CustomerInvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerCreditNote", x => x.Id);
                    table.CheckConstraint("CK_CustomerCreditNote_Status_Valid", "[Status] IN ('Draft', 'Issued', 'Applied', 'Voided')");
                    table.ForeignKey(
                        name: "FK_CustomerCreditNote_CustomerInvoice_CustomerInvoiceId",
                        column: x => x.CustomerInvoiceId,
                        principalSchema: "finance",
                        principalTable: "CustomerInvoice",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditNote_BranchId",
                schema: "finance",
                table: "CustomerCreditNote",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditNote_CustomerId",
                schema: "finance",
                table: "CustomerCreditNote",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditNote_CustomerId_NoteNumber",
                schema: "finance",
                table: "CustomerCreditNote",
                columns: new[] { "CustomerId", "NoteNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditNote_CustomerInvoiceId",
                schema: "finance",
                table: "CustomerCreditNote",
                column: "CustomerInvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditNote_Status",
                schema: "finance",
                table: "CustomerCreditNote",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CustomerCreditNote",
                schema: "finance");
        }
    }
}
