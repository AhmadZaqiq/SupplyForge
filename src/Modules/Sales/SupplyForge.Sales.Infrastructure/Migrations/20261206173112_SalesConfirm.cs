using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Sales.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SalesConfirm : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConfirmedAt",
                schema: "sales",
                table: "SalesOrder",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SalesOrder_ConfirmedAt",
                schema: "sales",
                table: "SalesOrder",
                column: "ConfirmedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SalesOrder_ConfirmedAt",
                schema: "sales",
                table: "SalesOrder");

            migrationBuilder.DropColumn(
                name: "ConfirmedAt",
                schema: "sales",
                table: "SalesOrder");
        }
    }
}
