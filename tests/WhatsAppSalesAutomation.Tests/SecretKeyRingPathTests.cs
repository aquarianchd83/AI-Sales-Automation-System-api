using WhatsAppSalesAutomation.Infrastructure.Settings;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

public class SecretKeyRingPathTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "site", "api");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Without_a_configured_path_the_ring_is_App_Data_keys(string? configured)
    {
        var path = AppSettingsSecretProtection.ResolveKeyRingPath(configured, Root);

        Assert.Equal(Path.Combine(Root, "App_Data", "keys"), path);
        Assert.True(AppSettingsSecretProtection.IsInsideAppFolder(path, Root));
    }

    [Fact]
    public void A_configured_folder_outside_the_app_is_used_as_is()
    {
        var outside = Path.Combine(Path.GetTempPath(), "keys-outside");

        var path = AppSettingsSecretProtection.ResolveKeyRingPath(outside, Root);

        Assert.Equal(Path.GetFullPath(outside), path);
        Assert.False(AppSettingsSecretProtection.IsInsideAppFolder(path, Root));
    }
}
