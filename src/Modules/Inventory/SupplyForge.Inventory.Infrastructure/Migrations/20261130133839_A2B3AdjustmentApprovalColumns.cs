using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Inventory.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class A2B3AdjustmentApprovalColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ApprovedByUserId",
                schema: "inventory",
                table: "Transfer",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CreatedByUserId",
                schema: "inventory",
                table: "Transfer",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DestBranchId",
                schema: "inventory",
                table: "Transfer",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ApprovedByUserId",
                schema: "inventory",
                table: "Adjustment",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CreatedByUserId",
                schema: "inventory",
                table: "Adjustment",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ApprovedByUserId",
                schema: "inventory",
                table: "Transfer");

            migrationBuilder.DropColumn(
                name: "CreatedByUserId",
                schema: "inventory",
                table: "Transfer");

            migrationBuilder.DropColumn(
                name: "DestBranchId",
                schema: "inventory",
                table: "Transfer");

            migrationBuilder.DropColumn(
                name: "ApprovedByUserId",
                schema: "inventory",
                table: "Adjustment");

            migrationBuilder.DropColumn(
                name: "CreatedByUserId",
                schema: "inventory",
                table: "Adjustment");
        }
    }
}
