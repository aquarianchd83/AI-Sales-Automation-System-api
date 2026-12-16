using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WhatsAppSalesAutomation.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TemplatesPerWhatsAppAccount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MessageTemplates_TenantId_WhatsAppTemplateName_Language",
                table: "MessageTemplates");

            migrationBuilder.CreateIndex(
                name: "IX_MessageTemplates_TenantId_WhatsAppTemplateName_Language",
                table: "MessageTemplates",
                columns: new[] { "TenantId", "WhatsAppTemplateName", "Language" },
                unique: true,
                filter: "[WhatsAppBusinessAccountId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MessageTemplates_TenantId_WhatsAppTemplateName_Language_WhatsAppBusinessAccountId",
                table: "MessageTemplates",
                columns: new[] { "TenantId", "WhatsAppTemplateName", "Language", "WhatsAppBusinessAccountId" },
                unique: true,
                filter: "[WhatsAppBusinessAccountId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MessageTemplates_TenantId_WhatsAppTemplateName_Language",
                table: "MessageTemplates");

            migrationBuilder.DropIndex(
                name: "IX_MessageTemplates_TenantId_WhatsAppTemplateName_Language_WhatsAppBusinessAccountId",
                table: "MessageTemplates");

            migrationBuilder.CreateIndex(
                name: "IX_MessageTemplates_TenantId_WhatsAppTemplateName_Language",
                table: "MessageTemplates",
                columns: new[] { "TenantId", "WhatsAppTemplateName", "Language" },
                unique: true);
        }
    }
}
