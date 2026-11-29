using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupplyForge.Integrations.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxDispatcherColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "CorrelationId",
                schema: "integrations",
                table: "OutboxMessage",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BranchId",
                schema: "integrations",
                table: "OutboxMessage",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CausationId",
                schema: "integrations",
                table: "OutboxMessage",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ClaimedAt",
                schema: "integrations",
                table: "OutboxMessage",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextAttemptAt",
                schema: "integrations",
                table: "OutboxMessage",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessage_Status_NextAttemptAt",
                schema: "integrations",
                table: "OutboxMessage",
                columns: new[] { "Status", "NextAttemptAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxMessage_Status_NextAttemptAt",
                schema: "integrations",
                table: "OutboxMessage");

            migrationBuilder.DropColumn(
                name: "BranchId",
                schema: "integrations",
                table: "OutboxMessage");

            migrationBuilder.DropColumn(
                name: "CausationId",
                schema: "integrations",
                table: "OutboxMessage");

            migrationBuilder.DropColumn(
                name: "ClaimedAt",
                schema: "integrations",
                table: "OutboxMessage");

            migrationBuilder.DropColumn(
                name: "NextAttemptAt",
                schema: "integrations",
                table: "OutboxMessage");

            migrationBuilder.AlterColumn<string>(
                name: "CorrelationId",
                schema: "integrations",
                table: "OutboxMessage",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200,
                oldNullable: true);
        }
    }
}
