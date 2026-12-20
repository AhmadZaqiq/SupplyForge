using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.MasterData.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FIN020CustomerPaymentTerm : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PaymentTermId",
                schema: "master_data",
                table: "Customer",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Customer_PaymentTermId",
                schema: "master_data",
                table: "Customer",
                column: "PaymentTermId");

            migrationBuilder.AddForeignKey(
                name: "FK_Customer_PaymentTerm_PaymentTermId",
                schema: "master_data",
                table: "Customer",
                column: "PaymentTermId",
                principalSchema: "master_data",
                principalTable: "PaymentTerm",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Customer_PaymentTerm_PaymentTermId",
                schema: "master_data",
                table: "Customer");

            migrationBuilder.DropIndex(
                name: "IX_Customer_PaymentTermId",
                schema: "master_data",
                table: "Customer");

            migrationBuilder.DropColumn(
                name: "PaymentTermId",
                schema: "master_data",
                table: "Customer");
        }
    }
}
