using WhatsAppSalesAutomation.Application.Campaigns;
using WhatsAppSalesAutomation.Application.Platform;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

public class CampaignStartInfoTests
{
    [Theory]
    [InlineData("* * * * *", 1)]
    [InlineData("*/5 * * * *", 5)]
    [InlineData("*/10 * * * *", 10)]
    [InlineData("0 6 * * *", null)]
    [InlineData("0 * * * *", null)]
    [InlineData("", null)]
    public void Minutes_between_checks_reads_simple_every_n_minutes_schedules(string cron, int? expected)
        => Assert.Equal(expected, CampaignService.MinutesBetweenChecks(cron));

    [Fact]
    public void New_tenants_get_campaign_sending_jobs_every_five_minutes()
    {
        foreach (var key in TenantJobCatalog.OldDailyCrons.Keys)
            Assert.Equal(TenantJobCatalog.PollCron, TenantJobCatalog.All.Single(d => d.Key == key).DefaultCron);
    }
}
