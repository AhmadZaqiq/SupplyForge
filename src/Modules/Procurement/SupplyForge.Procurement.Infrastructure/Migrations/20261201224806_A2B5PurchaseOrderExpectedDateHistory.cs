using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Procurement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class A2B5PurchaseOrderExpectedDateHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PurchaseOrderExpectedDateHistory",
                schema: "procurement",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PurchaseOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OldExpectedDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    NewExpectedDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ChangedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PurchaseOrderExpectedDateHistory", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderExpectedDateHistory_ChangedAt",
                schema: "procurement",
                table: "PurchaseOrderExpectedDateHistory",
                column: "ChangedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderExpectedDateHistory_PurchaseOrderId",
                schema: "procurement",
                table: "PurchaseOrderExpectedDateHistory",
                column: "PurchaseOrderId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PurchaseOrderExpectedDateHistory",
                schema: "procurement");
        }
    }
}
