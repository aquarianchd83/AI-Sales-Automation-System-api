using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Ai;
using WhatsAppSalesAutomation.Application.Common;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Consent;
using WhatsAppSalesAutomation.Application.Conversations;
using WhatsAppSalesAutomation.Application.Messaging;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Entities.Webhooks;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Webhooks;

public class InboundWebhookProcessor : IInboundWebhookProcessor
{
    /// <summary>How many times a status update referencing an unknown message is retried (see
    /// ApplyStatusUpdateAsync/ProcessAsync) before giving up. The race this covers - our own send
    /// finishing its SaveChangesAsync a beat after Meta's webhook for it arrives - normally resolves
    /// within seconds; InboundWebhookProcessingJob owns the actual delay between attempts.</summary>
    private const int MaxAttempts = 6;

    private readonly IApplicationDbContext _context;
    private readonly IDateTimeProvider _dateTime;
    private readonly IWhatsAppWebhookParser _parser;
    private readonly IConversationService _conversations;
    private readonly IConversationOrchestrator _orchestrator;
    private readonly INotificationService _notifications;
    private readonly ITenantContext _tenantContext;
    private readonly ILogger<InboundWebhookProcessor> _logger;
    private readonly IConsentInvitationService _consent;

    private readonly WhatsAppSalesAutomation.Application.Platform.IProviderAlertService? _providerAlerts;

    public InboundWebhookProcessor(
        IApplicationDbContext context,
        IDateTimeProvider dateTime,
        IWhatsAppWebhookParser parser,
        IConversationService conversations,
        IConversationOrchestrator orchestrator,
        INotificationService notifications,
        ITenantContext tenantContext,
        ILogger<InboundWebhookProcessor> logger,
        IConsentInvitationService consent,
        WhatsAppSalesAutomation.Application.Platform.IProviderAlertService? providerAlerts = null)
    {
        _providerAlerts = providerAlerts;
        _consent = consent;
        _context = context;
        _dateTime = dateTime;
        _parser = parser;
        _conversations = conversations;
        _orchestrator = orchestrator;
        _notifications = notifications;
        _tenantContext = tenantContext;
        _logger = logger;
    }

    public async Task<Guid> RecordAsync(Guid tenantId, string eventType, string rawPayload, CancellationToken cancellationToken = default)
    {
        // Called from the webhook controller's own request scope, which already has no ambient
        // tenant (the request is anonymous) - this is the first point tenantId, resolved by the
        // caller off Meta's phone_number_id, becomes the ambient tenant for the rest of this scope.
        _tenantContext.SetTenant(tenantId);
        using var logScope = TenantLogScope.Begin(_logger, tenantId);

        var webhookEvent = new WebhookEvent
        {
            Provider = "WhatsApp",
            EventType = eventType,
            RawPayload = rawPayload,
            ReceivedAt = _dateTime.UtcNow
        };

        _context.WebhookEvents.Add(webhookEvent);
        await _context.SaveChangesAsync(cancellationToken);

        return webhookEvent.Id;
    }

    public async Task<WebhookProcessOutcome> ProcessAsync(Guid tenantId, Guid webhookEventId, int attempt = 1, CancellationToken cancellationToken = default)
    {
        // Called from InboundWebhookProcessingJob's own Hangfire scope, which starts with no ambient
        // tenant at all (unlike the original request scope, that scope never went through
        // RecordAsync) - tenantId is threaded through explicitly as a job argument for exactly this.
        _tenantContext.SetTenant(tenantId);
        using var logScope = TenantLogScope.Begin(_logger, tenantId);

        var webhookEvent = await _context.WebhookEvents.FirstOrDefaultAsync(w => w.Id == webhookEventId, cancellationToken);
        if (webhookEvent is null)
        {
            _logger.LogWarning("WebhookEvent {Id} not found when processing was attempted", webhookEventId);
            return WebhookProcessOutcome.Completed;
        }

        // Any failure here - malformed payload, an unexpected data shape - is caught and recorded on
        // the WebhookEvent itself rather than left to Hangfire's own automatic retry: those are
        // payload-shape problems retrying will not fix, and this guarantees the row always ends in a
        // terminal, inspectable state (Processed/Duplicate/Failed) instead of looping or vanishing.
        try
        {
            var parsed = _parser.Parse(webhookEvent.RawPayload);
            var processedAnything = false;
            var anyMessageNotFound = false;

            foreach (var status in parsed.Statuses)
            {
                var outcome = await ApplyStatusUpdateAsync(status, parsed.Provider, cancellationToken);
                processedAnything |= outcome == StatusApplyOutcome.Applied;
                anyMessageNotFound |= outcome == StatusApplyOutcome.MessageNotFound;
            }

            foreach (var message in parsed.Messages)
                processedAnything |= await ProcessInboundMessageAsync(tenantId, message, parsed.Provider, cancellationToken);

            foreach (var synced in parsed.SyncedMessages ?? Array.Empty<WhatsAppSyncedMessage>())
                processedAnything |= await ProcessSyncedMessageAsync(tenantId, synced, parsed.Provider, cancellationToken);

            webhookEvent.WhatsAppMessageId ??= parsed.Messages.FirstOrDefault()?.WhatsAppMessageId
                ?? parsed.Statuses.FirstOrDefault()?.WhatsAppMessageId;

            // A status update whose message isn't found yet is very likely a race with our own send
            // still committing its WhatsAppMessageId (see CampaignSendService/ConversationService),
            // not a real problem with the event - reprocessing the whole event later is safe (every
            // effect here is idempotent) and normally resolves it within seconds. Without this, such
            // an update was previously indistinguishable from a genuine duplicate and silently
            // dropped forever - the exact bug being fixed here.
            if (anyMessageNotFound && attempt < MaxAttempts)
            {
                webhookEvent.ProcessingStatus = WebhookProcessingStatus.PendingRetry;
                await _context.SaveChangesAsync(cancellationToken);
                return WebhookProcessOutcome.RetryNeeded;
            }

            if (anyMessageNotFound)
            {
                // Retries exhausted - the referenced message will very likely never exist (e.g. it
                // predates this system). Record it as a real, inspectable terminal outcome rather than
                // the misleading "Duplicate" a plain processedAnything=false would otherwise produce.
                _logger.LogWarning(
                    "WebhookEvent {Id} still references an unknown message after {Attempts} attempts - giving up",
                    webhookEventId, attempt);
                webhookEvent.ProcessingStatus = processedAnything ? WebhookProcessingStatus.Processed : WebhookProcessingStatus.Failed;
                webhookEvent.ProcessingError = $"One or more status updates referenced a message this system never recorded, after {attempt} attempts.";
            }
            else
            {
                webhookEvent.ProcessingStatus = processedAnything ? WebhookProcessingStatus.Processed : WebhookProcessingStatus.Duplicate;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process WebhookEvent {Id}", webhookEventId);
            webhookEvent.ProcessingStatus = WebhookProcessingStatus.Failed;
            webhookEvent.ProcessingError = ex.Message;
        }

        webhookEvent.ProcessedAt = _dateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
        return WebhookProcessOutcome.Completed;
    }

    /// <summary>MessageNotFound signals a retry-worthy condition to ProcessAsync (see MaxAttempts)
    /// rather than a permanent no-op - almost always the race described there. NoChange covers a
    /// genuine duplicate delivery, or an out-of-order/stale status that would move the message
    /// backwards (see CanAdvanceTo) - neither is worth retrying.</summary>
    private enum StatusApplyOutcome { Applied, NoChange, MessageNotFound }

    private async Task<StatusApplyOutcome> ApplyStatusUpdateAsync(WhatsAppStatusUpdate status, string provider, CancellationToken cancellationToken)
    {
        // Provider ids are only unique within their provider, so the lookup is scoped by it.
        var message = await _context.Messages.FirstOrDefaultAsync(m => m.Provider == provider && m.WhatsAppMessageId == status.WhatsAppMessageId, cancellationToken);
        if (message is null)
            return await ApplyTestMessageStatusAsync(status, cancellationToken);

        var newStatus = status.Status.ToLowerInvariant() switch
        {
            "sent" => MessageStatus.Sent,
            "delivered" => MessageStatus.Delivered,
            "read" => MessageStatus.Read,
            "failed" => MessageStatus.Failed,
            _ => (MessageStatus?)null
        };

        if (newStatus is null || !CanAdvanceTo(message.Status, newStatus.Value))
            return StatusApplyOutcome.NoChange;

        message.Status = newStatus.Value;
        if (newStatus == MessageStatus.Delivered)
            message.DeliveredAt ??= status.Timestamp;
        if (newStatus == MessageStatus.Read)
            message.ReadAt ??= status.Timestamp;
        if (newStatus == MessageStatus.Failed)
            // Meta's own explanation for the rejection (template/policy/window violation, invalid
            // recipient, etc.) - this field used to only ever be populated on a *synchronous* send
            // failure (see CampaignSendService/ConversationService), so a webhook-driven rejection
            // looked identical to a message that simply never advanced. Falls back to any reason
            // already on the row rather than clobbering it with null if Meta ever omits errors.
            message.FailureReason = status.FailureReason ?? message.FailureReason;

        // Meta's payment refusal (131042) arrives here, not on the send call: tell the platform admin and the tenant. A delivered message shows it works again.
        if (_providerAlerts is not null)
        {
            if (newStatus == MessageStatus.Failed && WhatsAppSalesAutomation.Application.Platform.ProviderBillingErrors.IsMetaPaymentBlocked(status.FailureReason))
                await _providerAlerts.ReportAsync(
                    WhatsAppSalesAutomation.Application.Platform.ProviderNames.MetaWhatsApp,
                    WhatsAppSalesAutomation.Application.Platform.ProviderAlertKinds.PaymentBlocked, message.TenantId, status.FailureReason, cancellationToken);
            else if (newStatus is MessageStatus.Delivered or MessageStatus.Read)
                await _providerAlerts.ResolveIfOpenAsync(WhatsAppSalesAutomation.Application.Platform.ProviderNames.MetaWhatsApp, message.TenantId, cancellationToken);
        }

        return StatusApplyOutcome.Applied;
    }

    /// <summary>A "send a test message" from a tenant's WhatsApp Settings is not a campaign message: it is kept with the platform's test messages
    /// (Delivery Tracking &gt; Test Message), so its receipts are applied there. Anything else is still an unknown message.</summary>
    private async Task<StatusApplyOutcome> ApplyTestMessageStatusAsync(WhatsAppStatusUpdate status, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(status.WhatsAppMessageId))
            return StatusApplyOutcome.MessageNotFound;
        var test = await _context.PlatformConversationMessages.FirstOrDefaultAsync(
            m => m.IsTest && m.WhatsAppMessageId == status.WhatsAppMessageId, cancellationToken);
        if (test is null)
            return StatusApplyOutcome.MessageNotFound;

        var next = status.Status.ToLowerInvariant() switch
        {
            "sent" => MessageStatus.Sent,
            "delivered" => MessageStatus.Delivered,
            "read" => MessageStatus.Read,
            "failed" => MessageStatus.Failed,
            _ => (MessageStatus?)null
        };
        if (next is not { } n)
            return StatusApplyOutcome.NoChange;

        var at = status.Timestamp == default ? _dateTime.UtcNow : DateTime.SpecifyKind(status.Timestamp, DateTimeKind.Utc);
        var changed = false;
        if (n == MessageStatus.Delivered && test.DeliveredAtUtc is null) { test.DeliveredAtUtc = at; changed = true; }
        if (n == MessageStatus.Read && test.ReadAtUtc is null) { test.ReadAtUtc = at; changed = true; }
        if (n == MessageStatus.Failed && test.FailedAtUtc is null) { test.FailedAtUtc = at; changed = true; }

        static int Rank(MessageStatus s) => s switch { MessageStatus.Queued => 0, MessageStatus.Sent => 1, MessageStatus.Delivered => 2, MessageStatus.Read => 3, _ => -1 };
        if (n == MessageStatus.Failed)
        {
            test.Status = MessageStatus.Failed;
            test.ErrorMessage = status.FailureReason ?? test.ErrorMessage ?? "WhatsApp did not deliver the message.";
            changed = true;
        }
        else if (test.Status != MessageStatus.Failed && Rank(n) > Rank(test.Status))
        {
            test.Status = n;
            changed = true;
        }
        return changed ? StatusApplyOutcome.Applied : StatusApplyOutcome.NoChange;
    }

    /// <summary>
    /// Explicit transition table rather than a numeric Ord comparison: MessageStatus's own int values
    /// put Failed=4 after Read=3, which would let a stale "failed" event wrongly regress an
    /// already-Read message if compared as plain numbers.
    /// </summary>
    private static bool CanAdvanceTo(MessageStatus current, MessageStatus incoming)
    {
        if (current == MessageStatus.Read)
            return false;

        return incoming switch
        {
            MessageStatus.Sent => current == MessageStatus.Queued,
            MessageStatus.Delivered => current is MessageStatus.Queued or MessageStatus.Sent,
            MessageStatus.Read => current is MessageStatus.Queued or MessageStatus.Sent or MessageStatus.Delivered,
            MessageStatus.Failed => current is MessageStatus.Queued or MessageStatus.Sent,
            _ => false
        };
    }

    /// <summary>
    /// Coexistence: a message written on the WhatsApp Business app (echo) or a message of the chat history shared at onboarding. It is
    /// only stored, so the tenant can read the whole conversation in the web app: no AI reply, no opt-out or consent handling, no
    /// campaign-reply marking and no notification (these are not new messages the customer just sent).
    /// </summary>
    private async Task<bool> ProcessSyncedMessageAsync(Guid tenantId, WhatsAppSyncedMessage synced, string provider, CancellationToken cancellationToken)
    {
        if (await _context.Messages.AnyAsync(m => m.Provider == provider && m.WhatsAppMessageId == synced.WhatsAppMessageId, cancellationToken))
            return false;

        if (!PhoneNumberNormalizer.TryNormalize(synced.CustomerPhone, out var phoneNumber))
            phoneNumber = synced.CustomerPhone.StartsWith('+') ? synced.CustomerPhone : $"+{synced.CustomerPhone}";

        var customer = await _context.Customers.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.PhoneNumberE164 == phoneNumber, cancellationToken);
        if (customer is null)
        {
            customer = new Customer
            {
                PhoneNumberE164 = phoneNumber,
                Source = "WhatsApp Business app",
                OptInStatus = await WhatsAppSalesAutomation.Application.Customers.ConsentPolicy.InitialStatusAsync(_context, tenantId, cancellationToken)
            };
            _context.Customers.Add(customer);
            await _context.SaveChangesAsync(cancellationToken);
        }
        else if (customer.IsDeleted)
        {
            customer.IsDeleted = false;
            customer.DeletedAt = null;
        }

        var conversationId = await _conversations.GetOrCreateActiveConversationIdAsync(customer.Id, cancellationToken);
        var conversation = await _context.Conversations.FirstAsync(c => c.Id == conversationId, cancellationToken);
        if (conversation.LastMessageAt is null || synced.Timestamp > conversation.LastMessageAt)
            conversation.LastMessageAt = synced.Timestamp;
        if (!synced.FromBusiness && (conversation.LastInboundMessageAt is null || synced.Timestamp > conversation.LastInboundMessageAt))
            conversation.LastInboundMessageAt = synced.Timestamp;

        var text = synced.TextBody;
        if (text is null && !string.Equals(synced.MessageType, "text", StringComparison.OrdinalIgnoreCase))
            text = $"[{synced.MessageType} message - open it in the WhatsApp Business app]";

        _context.Messages.Add(new Message
        {
            CustomerId = customer.Id,
            ConversationId = conversationId,
            Direction = synced.FromBusiness ? MessageDirection.Outbound : MessageDirection.Inbound,
            MessageType = MessageType.Text,
            Text = text,
            WhatsAppMessageId = synced.WhatsAppMessageId,
            Provider = provider,
            IdempotencyKey = provider == WhatsAppProviders.Meta ? $"synced:{synced.WhatsAppMessageId}" : $"synced:{provider}:{synced.WhatsAppMessageId}",
            Status = synced.FromBusiness ? MessageStatus.Sent : MessageStatus.Delivered,
            SentAt = synced.Timestamp,
            DeliveredAt = synced.FromBusiness ? null : synced.Timestamp
        });
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<bool> ProcessInboundMessageAsync(Guid tenantId, InboundWhatsAppMessage inbound, string provider, CancellationToken cancellationToken)
    {
        // Not tenant-scoped: WhatsAppMessageId is the provider's own id for the message, unique within
        // that provider regardless of which tenant's number received it, so a plain (filtered-to-this-tenant-anyway)
        // lookup scoped by provider is already correct dedup - no IgnoreQueryFilters needed here.
        var alreadyRecorded = await _context.Messages.AnyAsync(m => m.Provider == provider && m.WhatsAppMessageId == inbound.WhatsAppMessageId, cancellationToken);
        if (alreadyRecorded)
            return false;

        if (!PhoneNumberNormalizer.TryNormalize(inbound.FromPhone, out var phoneNumber))
        {
            // Meta always sends digits shaped like a real number here - this should not happen in
            // practice, but falling back to a '+'-prefixed raw value keeps the message from being
            // silently dropped over a normalization edge case.
            phoneNumber = inbound.FromPhone.StartsWith('+') ? inbound.FromPhone : $"+{inbound.FromPhone}";
        }

        // Tenant-scoped, not just IgnoreQueryFilters(PhoneNumberE164) - the same phone number can
        // message two different tenants' WABAs (CustomerConfiguration's unique index is now
        // (TenantId, PhoneNumberE164), not PhoneNumberE164 alone), so a global lookup here would find
        // - and silently attach this message to - another tenant's customer row. Still explicitly
        // ignoring only the soft-delete half of the filter (see the IsDeleted branch just below),
        // never tenant isolation.
        var customer = await _context.Customers.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.PhoneNumberE164 == phoneNumber, cancellationToken);

        if (customer is null)
        {
            // Auto-created because someone messaging us is real, actionable inbound contact an agent
            // needs to see - but this does NOT opt them into marketing. PendingOptIn stays the
            // default; being able to reply to an inbound message and being allowed to receive a
            // campaign are two separate permissions in this system, same as everywhere else.
            customer = new Customer
            {
                PhoneNumberE164 = phoneNumber,
                FirstName = inbound.ContactName,
                Source = "Inbound",
                // PendingOptIn, or WaitingForConsent when the tenant requires consent.
                OptInStatus = await WhatsAppSalesAutomation.Application.Customers.ConsentPolicy.InitialStatusAsync(
                    _context, tenantId, cancellationToken)
            };
            _context.Customers.Add(customer);
            await _context.SaveChangesAsync(cancellationToken);
        }
        else if (customer.IsDeleted)
        {
            // Reactivate rather than create a second row for the same number - the unique index on
            // PhoneNumberE164 covers soft-deleted rows too (see CustomerService's own reasoning).
            customer.IsDeleted = false;
            customer.DeletedAt = null;
        }

        // Layers 1 and 2 - the deterministic ones. Layer 3 (the model's own reading) runs later, in
        // the orchestrator, and only for messages that get that far. See OptOutDetector.
        var optOutSource = OptOutDetector.Detect(inbound.TextBody);
        var isOptOut = optOutSource is not null;

        if (isOptOut && customer.OptInStatus != OptInStatus.OptedOut)
        {
            customer.OptInStatus = OptInStatus.OptedOut;
            customer.OptOutTimestamp = _dateTime.UtcNow;
            customer.OptOutSource = optOutSource;

            _logger.LogInformation(
                "Customer {CustomerId} opted out via {OptOutSource} on an inbound message",
                customer.Id, optOutSource);
        }

        var conversationId = await _conversations.GetOrCreateActiveConversationIdAsync(customer.Id, cancellationToken);
        var conversation = await _context.Conversations.FirstAsync(c => c.Id == conversationId, cancellationToken);
        conversation.LastMessageAt = inbound.Timestamp;
        conversation.LastInboundMessageAt = inbound.Timestamp;

        var message = new Message
        {
            CustomerId = customer.Id,
            ConversationId = conversationId,
            Direction = MessageDirection.Inbound,
            MessageType = string.Equals(inbound.MessageType, "text", StringComparison.OrdinalIgnoreCase)
                ? MessageType.Text
                : MessageType.Interactive,
            Text = inbound.TextBody,
            WhatsAppMessageId = inbound.WhatsAppMessageId,
            Provider = provider,
            // Kept populated for every Message row regardless of direction (see Message.IdempotencyKey),
            // even though WhatsAppMessageId's own unique index already guards inbound dedup on its own.
            // Meta keeps its original key; another provider's is prefixed so two providers' ids can never collide on this globally unique column.
            IdempotencyKey = provider == WhatsAppProviders.Meta ? $"inbound:{inbound.WhatsAppMessageId}" : $"inbound:{provider}:{inbound.WhatsAppMessageId}",
            // MessageStatus was designed for the outbound send lifecycle (Queued -> ... -> Read) and
            // has no dedicated "received" value for inbound - Delivered is the closest honest fit
            // ("this reached its destination", which for inbound is us), not Read, which for outbound
            // specifically means the customer read our message - an unrelated fact this enum does not
            // track for inbound at all. SentAt is reused the same way: the customer's own send time.
            Status = MessageStatus.Delivered,
            DeliveredAt = inbound.Timestamp,
            SentAt = inbound.Timestamp
        };
        _context.Messages.Add(message);
        await _context.SaveChangesAsync(cancellationToken);

        await MarkCampaignRepliesAsync(customer.Id, isOptOut, inbound.Timestamp, cancellationToken);

        // The customer messaging the business first is what answers an SMS invitation: consent is recorded with this message as the
        // evidence, and the campaign's first message follows. Never for a STOP, and after the reply-marking above so the message that
        // starts the conversation is not itself counted as a reply to the first message it triggers. A failure here must not lose the
        // inbound message, which is already saved and would be dropped as a duplicate on a retry.
        var consentOutcome = ConsentReplyOutcome.None;
        if (!isOptOut)
        {
            try
            {
                consentOutcome = await _consent.HandleInboundMessageAsync(
                    customer, new InboundConsentMessage(inbound.WhatsAppMessageId, inbound.TextBody, inbound.Timestamp), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not handle inbound message {WhatsAppMessageId} as an answer to a consent invitation", inbound.WhatsAppMessageId);
            }
        }

        if (isOptOut)
        {
            // Opting out is itself the resolution - Phase 1's rule is "stop all automation, log,
            // notify agent (no AI reply)", not "escalate", so no Handoff is raised for a pure STOP and
            // the orchestrator (which would otherwise attempt an AI reply or escalate) is never called.
        }
        else
        {
            // The AI/Human/Hybrid decision - auto-reply, escalate to a HumanHandoff, or defer entirely
            // to a human (Mode == Human) - is ConversationOrchestrator's job (architecture doc §8), not
            // this processor's. `message.Id` is populated by the SaveChangesAsync just above.
            // The campaign's first message has just gone out in answer to this "Hi" - the AI does not also reply to it.
            if (consentOutcome.FirstMessage?.Status != FirstMessageStatus.Sent)
                await _orchestrator.HandleInboundMessageAsync(conversationId, customer.Id, message.Id, cancellationToken);
        }

        await _notifications.NotifyNewInboundMessageAsync(conversationId, customer.Id, inbound.TextBody, cancellationToken);

        return true;
    }

    /// <summary>A reply ends a campaign's automation for that customer: everyone in a campaign who was sent a
    /// message and is awaiting a follow-up becomes Responded (or OptedOut when the reply is a STOP), with no
    /// further follow-up due. Customers still Pending were never contacted, so an unrelated message from them
    /// changes nothing. The row is concurrency-guarded against the follow-up scheduler, so a race is retried
    /// against the fresh row rather than lost.</summary>
    internal async Task MarkCampaignRepliesAsync(Guid customerId, bool isOptOut, DateTime repliedAtUtc, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var awaiting = await _context.CampaignCustomers
                .Where(cc => cc.CustomerId == customerId && cc.Status == CampaignCustomerStatus.AwaitingResponse)
                .ToListAsync(cancellationToken);
            if (awaiting.Count == 0)
                return;

            foreach (var cc in awaiting)
            {
                cc.Status = isOptOut ? CampaignCustomerStatus.OptedOut : CampaignCustomerStatus.Responded;
                cc.StoppedReason = isOptOut ? "Customer opted out" : "Customer replied";
                cc.LastCustomerResponseAt = repliedAtUtc;
                cc.NextFollowUpDueAt = null;
            }

            try
            {
                await _context.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 2)
            {
                _context.ResetChangeTracker();
            }
        }
    }
}
