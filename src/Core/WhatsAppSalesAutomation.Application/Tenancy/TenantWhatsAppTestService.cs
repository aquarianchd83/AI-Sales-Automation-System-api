using FluentValidation;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;

namespace WhatsAppSalesAutomation.Application.Tenancy;

public record SendTenantWhatsAppTestRequest(string To);

/// <summary>"Send a test message" on a tenant's WhatsApp Settings: sends Meta's own sample message (hello_world) from the tenant's SAVED number
/// to any number the tenant types, to prove the connection works end to end. Always answers with a plain-language result, never an HTTP error
/// for a Meta-side problem. Never fakes a send: a tenant with no saved connection is told so instead of silently using the simulator.</summary>
public interface ITenantWhatsAppTestService
{
    Task<DeliveryTestResultDto> SendTestAsync(string toPhone, CancellationToken cancellationToken = default);
}

public sealed class TenantWhatsAppTestService : ITenantWhatsAppTestService
{
    private readonly ITenantWhatsAppConfigProvider _config;
    private readonly IWhatsAppService _whatsApp;

    public TenantWhatsAppTestService(ITenantWhatsAppConfigProvider config, IWhatsAppService whatsApp)
    {
        _config = config;
        _whatsApp = whatsApp;
    }

    public async Task<DeliveryTestResultDto> SendTestAsync(string toPhone, CancellationToken cancellationToken = default)
    {
        if (!Auth.PhoneNumbers.TryNormalize(toPhone, out var phone))
            throw new ValidationException(new[]
            {
                new FluentValidation.Results.ValidationFailure("To", "Enter the WhatsApp number with the country code, for example +919876543210.")
            });

        var config = await _config.GetConfigForCurrentTenantAsync(cancellationToken);
        if (config is null || !config.IsConnected)
            return new DeliveryTestResultDto(false,
                "WhatsApp is not connected yet, so nothing was sent. Connect WhatsApp above (or save your WhatsApp details), then try again.");

        var sent = await _whatsApp.SendTemplateMessageAsync(
            phone, PlatformTemplateCatalog.ConnectionTestTemplate, PlatformTemplateCatalog.ConnectionTestLanguage, Array.Empty<string>(),
            cancellationToken: cancellationToken);

        if (sent.Success)
            return new DeliveryTestResultDto(true, $"Test message sent to {phone}. It should reach that WhatsApp in a few seconds.");

        var reason = string.IsNullOrWhiteSpace(sent.ErrorMessage) ? "WhatsApp did not accept the message." : sent.ErrorMessage.Trim();
        return new DeliveryTestResultDto(false,
            $"The test message was not sent. WhatsApp said: {reason} Check the number, press Verify, and if it still fails reconnect WhatsApp.");
    }
}
