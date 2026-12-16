using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using WhatsAppSalesAutomation.Infrastructure.Persistence;

#nullable disable

namespace WhatsAppSalesAutomation.Infrastructure.Migrations
{
    /// <summary>
    /// Campaign.ScheduledStartAt used to hold the tenant's own wall-clock digits (e.g. 17:00 for 5 PM in Kolkata). It now holds a real
    /// UTC instant like every other timestamp, so each existing value is converted from the tenant's timezone to UTC (a tenant with no
    /// timezone is India Standard Time). No schema change - the column type stays datetime2 - only the meaning of the data.
    /// Uses SQL Server's AT TIME ZONE so daylight saving is applied for the date of each campaign.
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261216120000_CampaignStartAtToUtc")]
    public partial class CampaignStartAtToUtc : Migration
    {
        private const string ZoneMap = @"
                CASE COALESCE(t.[Timezone], 'Asia/Kolkata')
                    WHEN 'UTC' THEN 'UTC'
                    WHEN 'America/Los_Angeles' THEN 'Pacific Standard Time'
                    WHEN 'America/Denver' THEN 'Mountain Standard Time'
                    WHEN 'America/Chicago' THEN 'Central Standard Time'
                    WHEN 'America/New_York' THEN 'Eastern Standard Time'
                    WHEN 'America/Toronto' THEN 'Eastern Standard Time'
                    WHEN 'America/Mexico_City' THEN 'Central Standard Time (Mexico)'
                    WHEN 'America/Sao_Paulo' THEN 'E. South America Standard Time'
                    WHEN 'Europe/London' THEN 'GMT Standard Time'
                    WHEN 'Europe/Madrid' THEN 'Romance Standard Time'
                    WHEN 'Europe/Paris' THEN 'Romance Standard Time'
                    WHEN 'Europe/Berlin' THEN 'W. Europe Standard Time'
                    WHEN 'Europe/Rome' THEN 'W. Europe Standard Time'
                    WHEN 'Europe/Amsterdam' THEN 'W. Europe Standard Time'
                    WHEN 'Europe/Moscow' THEN 'Russian Standard Time'
                    WHEN 'Africa/Cairo' THEN 'Egypt Standard Time'
                    WHEN 'Africa/Johannesburg' THEN 'South Africa Standard Time'
                    WHEN 'Asia/Dubai' THEN 'Arabian Standard Time'
                    WHEN 'Asia/Kolkata' THEN 'India Standard Time'
                    WHEN 'Asia/Dhaka' THEN 'Bangladesh Standard Time'
                    WHEN 'Asia/Bangkok' THEN 'SE Asia Standard Time'
                    WHEN 'Asia/Jakarta' THEN 'SE Asia Standard Time'
                    WHEN 'Asia/Singapore' THEN 'Singapore Standard Time'
                    WHEN 'Asia/Hong_Kong' THEN 'China Standard Time'
                    WHEN 'Asia/Shanghai' THEN 'China Standard Time'
                    WHEN 'Asia/Tokyo' THEN 'Tokyo Standard Time'
                    WHEN 'Australia/Perth' THEN 'W. Australia Standard Time'
                    WHEN 'Australia/Sydney' THEN 'AUS Eastern Standard Time'
                    WHEN 'Pacific/Auckland' THEN 'New Zealand Standard Time'
                    ELSE 'India Standard Time'
                END";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($@"
UPDATE c
SET c.[ScheduledStartAt] = CAST(((CAST(c.[ScheduledStartAt] AS datetime2) AT TIME ZONE z.[WindowsId]) AT TIME ZONE 'UTC') AS datetime2)
FROM [Campaigns] AS c
LEFT JOIN [Tenants] AS t ON t.[Id] = c.[TenantId]
CROSS APPLY (SELECT {ZoneMap} AS [WindowsId]) AS z
WHERE c.[ScheduledStartAt] IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($@"
UPDATE c
SET c.[ScheduledStartAt] = CAST(((CAST(c.[ScheduledStartAt] AS datetime2) AT TIME ZONE 'UTC') AT TIME ZONE z.[WindowsId]) AS datetime2)
FROM [Campaigns] AS c
LEFT JOIN [Tenants] AS t ON t.[Id] = c.[TenantId]
CROSS APPLY (SELECT {ZoneMap} AS [WindowsId]) AS z
WHERE c.[ScheduledStartAt] IS NOT NULL;");
        }
    }
}
