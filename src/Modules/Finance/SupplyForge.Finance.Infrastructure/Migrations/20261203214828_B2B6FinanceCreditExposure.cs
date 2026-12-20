using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B2B6FinanceCreditExposure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CreditReservation",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReservedAmount = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    ReleasedAmount = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    CorrelationId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CreditReservation", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CustomerCreditExposure",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OutstandingInvoices = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    OverdueAmount = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    OpenOrderExposure = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    CreditLimit = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    IsBlocked = table.Column<bool>(type: "bit", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerCreditExposure", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CreditReservation_CustomerId",
                schema: "finance",
                table: "CreditReservation",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_CreditReservation_CustomerId_SalesOrderId",
                schema: "finance",
                table: "CreditReservation",
                columns: new[] { "CustomerId", "SalesOrderId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditExposure_CustomerId",
                schema: "finance",
                table: "CustomerCreditExposure",
                column: "CustomerId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CreditReservation",
                schema: "finance");

            migrationBuilder.DropTable(
                name: "CustomerCreditExposure",
                schema: "finance");
        }
    }
}
