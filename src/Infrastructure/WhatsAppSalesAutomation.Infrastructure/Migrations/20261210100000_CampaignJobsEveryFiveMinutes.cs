using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WhatsAppSalesAutomation.Infrastructure.Migrations
{
    /// <summary>Moves the campaign sending jobs from the old once-a-day default to every 5 minutes, for tenants who never
    /// changed it. A schedule a person edited (any other value) is left alone.</summary>
    public partial class CampaignJobsEveryFiveMinutes : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"UPDATE TenantJobSchedules SET CronExpression = '*/5 * * * *'
WHERE (JobType = 'campaign-initial-sends' AND CronExpression = '0 6 * * *')
   OR (JobType = 'campaign-follow-ups' AND CronExpression = '0 7 * * *')
   OR (JobType = 'campaign-send-retries' AND CronExpression = '0 8 * * *');");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"UPDATE TenantJobSchedules SET CronExpression = CASE JobType
    WHEN 'campaign-initial-sends' THEN '0 6 * * *'
    WHEN 'campaign-follow-ups' THEN '0 7 * * *'
    ELSE '0 8 * * *' END
WHERE CronExpression = '*/5 * * * *' AND JobType IN ('campaign-initial-sends','campaign-follow-ups','campaign-send-retries');");
        }
    }
}
