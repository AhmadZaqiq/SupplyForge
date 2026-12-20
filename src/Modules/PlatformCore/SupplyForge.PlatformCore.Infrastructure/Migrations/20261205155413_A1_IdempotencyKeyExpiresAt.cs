using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.PlatformCore.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class A1_IdempotencyKeyExpiresAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ExpiresAt",
                schema: "platform",
                table: "IdempotencyKey",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_IdempotencyKey_Status_ExpiresAt",
                schema: "platform",
                table: "IdempotencyKey",
                columns: new[] { "Status", "ExpiresAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_IdempotencyKey_Status_ExpiresAt",
                schema: "platform",
                table: "IdempotencyKey");

            migrationBuilder.DropColumn(
                name: "ExpiresAt",
                schema: "platform",
                table: "IdempotencyKey");
        }
    }
}
