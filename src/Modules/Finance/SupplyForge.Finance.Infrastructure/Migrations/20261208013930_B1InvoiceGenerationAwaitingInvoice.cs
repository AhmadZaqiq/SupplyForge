using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B1InvoiceGenerationAwaitingInvoice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_InvoiceGenerationAttempt_Status_Valid",
                schema: "finance",
                table: "InvoiceGenerationAttempt");

            migrationBuilder.DropCheckConstraint(
                name: "CK_InvoiceGeneration_Status_Valid",
                schema: "finance",
                table: "InvoiceGeneration");

            migrationBuilder.AddCheckConstraint(
                name: "CK_InvoiceGenerationAttempt_Status_Valid",
                schema: "finance",
                table: "InvoiceGenerationAttempt",
                sql: "[Status] IN ('Succeeded', 'Failed', 'Processed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_InvoiceGeneration_Status_Valid",
                schema: "finance",
                table: "InvoiceGeneration",
                sql: "[Status] IN ('NotStarted', 'Pending', 'Succeeded', 'Failed', 'Skipped', 'AwaitingInvoice')");

            // Data fix: convert false-Succeeded rows (no CustomerInvoice linked) to AwaitingInvoice,
            // and their attempts to 'Processed'. Idempotent — no-ops if already converted.
            migrationBuilder.Sql(@"
UPDATE [finance].[InvoiceGeneration]
SET [Status] = 'AwaitingInvoice'
WHERE [Status] = 'Succeeded' AND [CustomerInvoiceId] IS NULL;

UPDATE [finance].[InvoiceGenerationAttempt]
SET [Status] = 'Processed'
WHERE [Status] = 'Succeeded'
  AND [InvoiceGenerationId] IN (
    SELECT [Id] FROM [finance].[InvoiceGeneration]
    WHERE [Status] = 'AwaitingInvoice' AND [CustomerInvoiceId] IS NULL
  );
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Reverse the data fix before restoring the narrow constraints so the
            // old CHECK lists hold for every row.
            migrationBuilder.Sql(@"
UPDATE [finance].[InvoiceGenerationAttempt]
SET [Status] = 'Succeeded'
WHERE [Status] = 'Processed';

UPDATE [finance].[InvoiceGeneration]
SET [Status] = 'Succeeded'
WHERE [Status] = 'AwaitingInvoice';
");

            migrationBuilder.DropCheckConstraint(
                name: "CK_InvoiceGenerationAttempt_Status_Valid",
                schema: "finance",
                table: "InvoiceGenerationAttempt");

            migrationBuilder.DropCheckConstraint(
                name: "CK_InvoiceGeneration_Status_Valid",
                schema: "finance",
                table: "InvoiceGeneration");

            migrationBuilder.AddCheckConstraint(
                name: "CK_InvoiceGenerationAttempt_Status_Valid",
                schema: "finance",
                table: "InvoiceGenerationAttempt",
                sql: "[Status] IN ('Succeeded', 'Failed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_InvoiceGeneration_Status_Valid",
                schema: "finance",
                table: "InvoiceGeneration",
                sql: "[Status] IN ('NotStarted', 'Pending', 'Succeeded', 'Failed', 'Skipped')");
        }
    }
}
