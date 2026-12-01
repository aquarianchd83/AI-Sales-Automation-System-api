using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using WhatsAppSalesAutomation.Application.SocialAds;
using WhatsAppSalesAutomation.Infrastructure.BackgroundJobs;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>The platform admin's Meta Ads switch: on unless a row says off, and the daily ad-spend sync honours it.</summary>
public class MetaAdsSwitchTests
{
    private static IConfiguration Config(string? value) => new ConfigurationBuilder()
        .AddInMemoryCollection(value is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { [MetaAdsSwitch.Key] = value })
        .Build();

    [Fact]
    public void It_is_on_when_nothing_has_been_saved() => Assert.True(MetaAdsSwitch.IsEnabled(Config(null)));

    [Fact]
    public void It_is_on_without_any_configuration() => Assert.True(MetaAdsSwitch.IsEnabled(null));

    [Theory]
    [InlineData("false")]
    [InlineData("FALSE")]
    public void It_is_off_when_a_row_says_false(string value) => Assert.False(MetaAdsSwitch.IsEnabled(Config(value)));

    [Fact]
    public async Task The_daily_sync_does_nothing_while_it_is_off()
    {
        var sync = new FakeSync();
        await new SocialAdSyncJob(sync, NullLogger<SocialAdSyncJob>.Instance, Config("false")).RunAsync();
        Assert.Equal(0, sync.Calls);
    }

    [Fact]
    public async Task The_daily_sync_runs_while_it_is_on()
    {
        var sync = new FakeSync();
        await new SocialAdSyncJob(sync, NullLogger<SocialAdSyncJob>.Instance, Config(null)).RunAsync();
        Assert.Equal(1, sync.Calls);
    }

    private sealed class FakeSync : ISocialAdSyncService
    {
        public int Calls { get; private set; }

        public Task<int> SyncAllAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(0);
        }

        public Task SyncTenantAsync(Guid tenantId, bool backfill, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
