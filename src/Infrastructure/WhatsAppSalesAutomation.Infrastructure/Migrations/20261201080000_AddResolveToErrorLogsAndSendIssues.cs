using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WhatsAppSalesAutomation.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddResolveToErrorLogsAndSendIssues : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ResolvedAtUtc",
                table: "ErrorLogEntries",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ResolvedManually",
                table: "SendIssues",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_ErrorLogEntries_ResolvedAtUtc",
                table: "ErrorLogEntries",
                column: "ResolvedAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ErrorLogEntries_ResolvedAtUtc",
                table: "ErrorLogEntries");

            migrationBuilder.DropColumn(
                name: "ResolvedAtUtc",
                table: "ErrorLogEntries");

            migrationBuilder.DropColumn(
                name: "ResolvedManually",
                table: "SendIssues");
        }
    }
}
