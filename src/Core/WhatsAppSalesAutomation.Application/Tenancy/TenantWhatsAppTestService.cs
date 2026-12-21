using FluentValidation;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Notifications;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Tenancy;

/// <param name="TemplateId">One of the tenant's own approved templates to send; null sends Meta's sample message (hello_world).</param>
public record SendTenantWhatsAppTestRequest(string To, Guid? TemplateId = null);

/// <summary>"Send a test message" on a tenant's WhatsApp Settings: sends Meta's own sample message (hello_world) from the tenant's SAVED number
/// to any number the tenant types, to prove the connection works end to end. Always answers with a plain-language result, never an HTTP error
/// for a Meta-side problem. Never fakes a send: a tenant with no saved connection is told so instead of silently using the simulator.</summary>
public interface ITenantWhatsAppTestService
{
    Task<DeliveryTestResultDto> SendTestAsync(string toPhone, Guid? templateId = null, CancellationToken cancellationToken = default);
}

public sealed class TenantWhatsAppTestService : ITenantWhatsAppTestService
{
    private readonly ITenantWhatsAppConfigProvider _config;
    private readonly IWhatsAppService _whatsApp;
    private readonly IApplicationDbContext _context;
    private readonly IMediaStorageService? _mediaStorage;
    private readonly IPlatformMessageLog? _messageLog;
    private readonly ITenantContext? _tenantContext;

    public TenantWhatsAppTestService(
        ITenantWhatsAppConfigProvider config, IWhatsAppService whatsApp, IApplicationDbContext context, IMediaStorageService? mediaStorage = null,
        IPlatformMessageLog? messageLog = null, ITenantContext? tenantContext = null)
    {
        _config = config;
        _whatsApp = whatsApp;
        _context = context;
        _mediaStorage = mediaStorage;
        _messageLog = messageLog;
        _tenantContext = tenantContext;
    }

    public async Task<DeliveryTestResultDto> SendTestAsync(string toPhone, Guid? templateId = null, CancellationToken cancellationToken = default)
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

        var templateName = PlatformTemplateCatalog.ConnectionTestTemplate;
        var language = PlatformTemplateCatalog.ConnectionTestLanguage;
        IReadOnlyList<string> values = Array.Empty<string>();
        string? mediaUrl = null;

        // No template picked: never fall back to Meta's hello_world when the connected account has its own approved template
        // (hello_world does not exist on every account and fails with "Template name does not exist in the translation").
        if (templateId is null)
        {
            var wabaId = (config.WhatsAppBusinessAccountId ?? "").Trim();
            templateId = await _context.MessageTemplates
                .Where(t => t.IsActive && t.WhatsAppTemplateStatus == WhatsAppTemplateStatus.Approved && t.WhatsAppBusinessAccountId == wabaId)
                .OrderBy(t => t.Name).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(cancellationToken);
        }

        if (templateId is { } id)
        {
            var template = await _context.MessageTemplates.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
            if (template is null)
                return new DeliveryTestResultDto(false, "That template was not found. Pick another one from the list.");
            if (template.WhatsAppTemplateStatus != WhatsAppTemplateStatus.Approved)
                return new DeliveryTestResultDto(false, $"\"{template.Name}\" is not approved by WhatsApp yet, so it cannot be sent. Pick an approved template.");

            // A template lives on one WhatsApp account; one from another account would fail at Meta with a confusing error.
            if (template.WhatsAppBusinessAccountId != (config.WhatsAppBusinessAccountId ?? "").Trim())
                return new DeliveryTestResultDto(false,
                    $"\"{template.Name}\" is not on the WhatsApp account you have connected now. Open Message Templates, click Sync all, then try again.");

            // Sample values stand in for a customer's name: the test goes to the number typed, who is not one of the customers.
            var sample = new Customer { FirstName = "Test", LastName = "User", PhoneNumberE164 = phone };
            values = TemplatePlaceholderResolver.Resolve(template.BodyText, sample).ParameterValues;
            mediaUrl = await TemplateHeaderImage.ResolveUrlAsync(_context, template, cancellationToken, _mediaStorage);
            templateName = template.WhatsAppTemplateName;
            language = template.Language;
        }

        var sent = await _whatsApp.SendTemplateMessageAsync(phone, templateName, language, values, mediaUrl, cancellationToken);

        // Remembered with Meta's message id so the delivery receipt can update it and Delivery Tracking (Test Message tab) can show it.
        if (_messageLog is not null)
            await _messageLog.RecordTestAsync(phone, _tenantContext?.TenantId, templateName, $"Test message: {templateName}",
                new DeliveryResult(sent.Success, sent.ErrorMessage, MessageId: sent.WhatsAppMessageId), "Tenant test (WhatsApp Settings)", cancellationToken);

        if (sent.Success)
            return new DeliveryTestResultDto(true, $"Test message sent to {phone}. It should reach that WhatsApp in a few seconds.");

        if (WhatsAppPaymentHelp.IsPaymentProblem(sent.ErrorMessage))
            return new DeliveryTestResultDto(false, "The test message was not sent. " + WhatsAppPaymentHelp.Blocked);

        var reason = string.IsNullOrWhiteSpace(sent.ErrorMessage) ? "WhatsApp did not accept the message." : sent.ErrorMessage.Trim();
        return new DeliveryTestResultDto(false,
            $"The test message was not sent. WhatsApp said: {reason} Check the number, press Verify, and if it still fails reconnect WhatsApp.");
    }
}
