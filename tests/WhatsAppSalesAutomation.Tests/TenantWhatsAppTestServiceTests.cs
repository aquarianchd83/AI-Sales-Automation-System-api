using FluentValidation;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Tenancy;

namespace WhatsAppSalesAutomation.Tests;

public sealed class TenantWhatsAppTestServiceTests
{
    private static TenantWhatsAppConfigDto Config(bool connected) =>
        new("123", "456", true, false, "v25.0", "https://graph.facebook.com/", connected, false, null);

    private static (TenantWhatsAppTestService Service, List<(string To, string Template)> Sent) Build(TenantWhatsAppConfigDto? config, WhatsAppSendResult result)
    {
        var sent = new List<(string, string)>();
        var configProvider = Fake.Of<ITenantWhatsAppConfigProvider>((m, _) =>
            m.Name == nameof(ITenantWhatsAppConfigProvider.GetConfigForCurrentTenantAsync) ? Task.FromResult(config) : throw new NotImplementedException(m.Name));
        var whatsApp = Fake.Of<IWhatsAppService>((m, a) =>
        {
            if (m.Name != nameof(IWhatsAppService.SendTemplateMessageAsync))
                throw new NotImplementedException(m.Name);
            sent.Add(((string)a![0]!, (string)a[1]!));
            return Task.FromResult(result);
        });
        return (new TenantWhatsAppTestService(configProvider, whatsApp), sent);
    }

    [Fact]
    public async Task Sends_the_sample_message_to_the_number_typed()
    {
        var (service, sent) = Build(Config(true), WhatsAppSendResult.Succeeded("wamid.1"));
        var result = await service.SendTestAsync("+91 98765 43210");
        Assert.True(result.Success);
        var only = Assert.Single(sent);
        Assert.Equal("hello_world", only.Template);
        Assert.Contains("9876543210", only.To);
    }

    [Fact]
    public async Task A_tenant_with_no_connection_is_told_so_and_nothing_is_sent()
    {
        var (service, sent) = Build(null, WhatsAppSendResult.Succeeded("x"));
        var result = await service.SendTestAsync("+919876543210");
        Assert.False(result.Success);
        Assert.Contains("not connected", result.Message);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task A_meta_refusal_comes_back_as_a_plain_failure()
    {
        var (service, _) = Build(Config(true), WhatsAppSendResult.Failed("Recipient not in allowed list."));
        var result = await service.SendTestAsync("+919876543210");
        Assert.False(result.Success);
        Assert.Contains("Recipient not in allowed list.", result.Message);
    }

    [Fact]
    public async Task A_bad_number_is_rejected_before_anything_is_sent()
    {
        var (service, sent) = Build(Config(true), WhatsAppSendResult.Succeeded("x"));
        await Assert.ThrowsAsync<ValidationException>(() => service.SendTestAsync("hello"));
        Assert.Empty(sent);
    }
}
