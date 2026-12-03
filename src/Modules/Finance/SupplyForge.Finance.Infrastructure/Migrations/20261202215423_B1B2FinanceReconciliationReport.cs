using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B1B2FinanceReconciliationReport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReconciliationMismatch",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReportId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DispatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    SkipReason = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Severity = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReconciliationMismatch", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ReconciliationReport",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RunAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    WindowStart = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    WindowEnd = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TotalChecked = table.Column<int>(type: "int", nullable: false),
                    MismatchCount = table.Column<int>(type: "int", nullable: false),
                    PendingCount = table.Column<int>(type: "int", nullable: false),
                    FailedCount = table.Column<int>(type: "int", nullable: false),
                    NotStartedCount = table.Column<int>(type: "int", nullable: false),
                    SkippedWithoutReasonCount = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReconciliationReport", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReconciliationMismatch_BranchId",
                schema: "finance",
                table: "ReconciliationMismatch",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_ReconciliationMismatch_DispatchId",
                schema: "finance",
                table: "ReconciliationMismatch",
                column: "DispatchId");

            migrationBuilder.CreateIndex(
                name: "IX_ReconciliationMismatch_ReportId",
                schema: "finance",
                table: "ReconciliationMismatch",
                column: "ReportId");

            migrationBuilder.CreateIndex(
                name: "IX_ReconciliationReport_BranchId",
                schema: "finance",
                table: "ReconciliationReport",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_ReconciliationReport_RunAt",
                schema: "finance",
                table: "ReconciliationReport",
                column: "RunAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReconciliationMismatch",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "ReconciliationReport",
                schema: "finance");
        }
    }
}
