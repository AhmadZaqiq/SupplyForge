using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Procurement.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class A2B8RequisitionApprovalColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CreatedByUserId",
                schema: "procurement",
                table: "PurchaseRequisition",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ApprovedByUserId",
                schema: "procurement",
                table: "PurchaseRequisition",
                type: "uniqueidentifier",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ApprovedByUserId",
                schema: "procurement",
                table: "PurchaseRequisition");

            migrationBuilder.DropColumn(
                name: "CreatedByUserId",
                schema: "procurement",
                table: "PurchaseRequisition");
        }
    }
}
