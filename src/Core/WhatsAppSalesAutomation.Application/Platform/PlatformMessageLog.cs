using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Common;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Notifications;
using WhatsAppSalesAutomation.Domain.Entities.Platform;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Platform;

/// <summary>
/// Remembers every WhatsApp message the platform sends from its own number outside the admin's chat window (billing and quota notices,
/// template test sends, operator alerts). The row is stored with the other platform messages, so the delivery webhook keeps its status
/// (sent / delivered / read / failed) up to date and Platform &gt; Tenants &gt; Delivery Tracking can show it.
/// </summary>
public interface IPlatformMessageLog
{
    /// <summary>Never throws: a log failure must not break the notice itself.</summary>
    Task RecordAsync(string toPhone, Guid? tenantId, string? templateName, string? body, DeliveryResult result, CancellationToken cancellationToken = default);

    /// <summary>Same, for a "send a test message" button: the row is flagged as a test (shown only on Delivery Tracking's Test Message tab, never in the admin chat).</summary>
    Task RecordTestAsync(string toPhone, Guid? tenantId, string? templateName, string? body, DeliveryResult result, string testSource, CancellationToken cancellationToken = default);
}

public class PlatformMessageLog : IPlatformMessageLog
{
    private readonly IApplicationDbContext _context;
    private readonly IDateTimeProvider _dateTime;
    private readonly ILogger<PlatformMessageLog> _logger;

    public PlatformMessageLog(IApplicationDbContext context, IDateTimeProvider dateTime, ILogger<PlatformMessageLog> logger)
    {
        _context = context;
        _dateTime = dateTime;
        _logger = logger;
    }

    public Task RecordAsync(string toPhone, Guid? tenantId, string? templateName, string? body, DeliveryResult result, CancellationToken cancellationToken = default)
        => RecordCoreAsync(toPhone, tenantId, templateName, body, result, null, cancellationToken);

    public Task RecordTestAsync(string toPhone, Guid? tenantId, string? templateName, string? body, DeliveryResult result, string testSource, CancellationToken cancellationToken = default)
        => RecordCoreAsync(toPhone, tenantId, templateName, body, result, testSource, cancellationToken);

    private async Task RecordCoreAsync(string toPhone, Guid? tenantId, string? templateName, string? body, DeliveryResult result, string? testSource, CancellationToken cancellationToken)
    {
        try
        {
            // Skipped = the platform number is not set up, so nothing was handed to WhatsApp and there is nothing to track.
            if (result.Skipped)
                return;
            if (!PhoneNumberNormalizer.TryNormalize(toPhone, out var phone))
                return;

            var now = _dateTime.UtcNow;
            var conversation = await _context.PlatformConversations.FirstOrDefaultAsync(c => c.PhoneE164 == phone, cancellationToken);
            if (conversation is null)
            {
                conversation = new PlatformConversation { PhoneE164 = phone, TenantId = tenantId };
                _context.PlatformConversations.Add(conversation);
            }
            else if (testSource is null && tenantId is not null && conversation.TenantId != tenantId)
            {
                conversation.TenantId = tenantId;
            }

            var text = body is { Length: > 4000 } ? body[..4000] : body;
            var message = new PlatformConversationMessage
            {
                Conversation = conversation,
                Direction = MessageDirection.Outbound,
                Body = text,
                TemplateName = templateName,
                WhatsAppMessageId = result.MessageId,
                Status = result.Success ? MessageStatus.Sent : MessageStatus.Failed,
                ErrorMessage = result.Success ? null : Truncate(result.Note ?? "WhatsApp did not accept the message.", 1000),
                SentAtUtc = now,
                IsTest = testSource is not null,
                TestSource = testSource,
                TestTenantId = testSource is null ? null : tenantId
            };
            _context.PlatformConversationMessages.Add(message);

            // A test message is not part of the admin chat, so it never changes the chat list preview.
            if (testSource is null && (conversation.LastMessageAtUtc is null || now >= conversation.LastMessageAtUtc))
            {
                conversation.LastMessageAtUtc = now;
                conversation.LastMessagePreview = Truncate(text, 200);
            }

            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record a platform WhatsApp message for delivery tracking");
        }
    }

    private static string? Truncate(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}
