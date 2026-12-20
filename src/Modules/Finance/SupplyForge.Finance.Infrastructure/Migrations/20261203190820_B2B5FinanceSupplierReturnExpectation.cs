using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Finance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class B2B5FinanceSupplierReturnExpectation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SupplierReturnExpectation",
                schema: "finance",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SupplierReturnId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SupplierId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShippedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CorrelationId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupplierReturnExpectation", x => x.Id);
                    table.CheckConstraint("CK_SupplierReturnExpectation_Status_Valid", "[Status] IN ('Expected', 'Noted')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_SupplierReturnExpectation_BranchId",
                schema: "finance",
                table: "SupplierReturnExpectation",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierReturnExpectation_Status",
                schema: "finance",
                table: "SupplierReturnExpectation",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierReturnExpectation_SupplierReturnId",
                schema: "finance",
                table: "SupplierReturnExpectation",
                column: "SupplierReturnId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SupplierReturnExpectation",
                schema: "finance");
        }
    }
}
