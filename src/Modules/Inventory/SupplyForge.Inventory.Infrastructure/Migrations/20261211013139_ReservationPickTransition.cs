using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Inventory.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ReservationPickTransition : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ConsumedQty",
                schema: "inventory",
                table: "Reservation",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "PickedQty",
                schema: "inventory",
                table: "Reservation",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "ShortQty",
                schema: "inventory",
                table: "Reservation",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "StagingLocationId",
                schema: "inventory",
                table: "Reservation",
                type: "uniqueidentifier",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ConsumedQty",
                schema: "inventory",
                table: "Reservation");

            migrationBuilder.DropColumn(
                name: "PickedQty",
                schema: "inventory",
                table: "Reservation");

            migrationBuilder.DropColumn(
                name: "ShortQty",
                schema: "inventory",
                table: "Reservation");

            migrationBuilder.DropColumn(
                name: "StagingLocationId",
                schema: "inventory",
                table: "Reservation");
        }
    }
}
