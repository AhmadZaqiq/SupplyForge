using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B1B1InitialFinance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "finance");

            migrationBuilder.CreateTable(
                name: "InvoiceGeneration",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DispatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    SkipReason = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    SkipComment = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    CustomerInvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvoiceGeneration", x => x.Id);
                    table.CheckConstraint("CK_InvoiceGeneration_Skip_Requires_Reason", "([Status] <> 'Skipped') OR ([SkipReason] IS NOT NULL AND [SkipComment] IS NOT NULL)");
                    table.CheckConstraint("CK_InvoiceGeneration_Status_Valid", "[Status] IN ('NotStarted', 'Pending', 'Succeeded', 'Failed', 'Skipped')");
                });

            migrationBuilder.CreateTable(
                name: "InvoiceGenerationAttempt",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InvoiceGenerationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AttemptNumber = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Error = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvoiceGenerationAttempt", x => x.Id);
                    table.CheckConstraint("CK_InvoiceGenerationAttempt_Status_Valid", "[Status] IN ('Succeeded', 'Failed')");
                    table.ForeignKey(
                        name: "FK_InvoiceGenerationAttempt_InvoiceGeneration_InvoiceGenerationId",
                        column: x => x.InvoiceGenerationId,
                        principalSchema: "finance",
                        principalTable: "InvoiceGeneration",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceGeneration_BranchId",
                schema: "finance",
                table: "InvoiceGeneration",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceGeneration_DispatchId",
                schema: "finance",
                table: "InvoiceGeneration",
                column: "DispatchId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceGeneration_Status",
                schema: "finance",
                table: "InvoiceGeneration",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceGenerationAttempt_InvoiceGenerationId",
                schema: "finance",
                table: "InvoiceGenerationAttempt",
                column: "InvoiceGenerationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InvoiceGenerationAttempt",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "InvoiceGeneration",
                schema: "finance");
        }
    }
}
