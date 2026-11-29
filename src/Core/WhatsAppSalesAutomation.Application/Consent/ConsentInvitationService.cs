using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Messaging;
using WhatsAppSalesAutomation.Application.Quota;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Consent;

/// <inheritdoc />
public class ConsentInvitationService : IConsentInvitationService
{
    /// <summary>
    /// The scope recorded when a customer answers the invitation. They messaged the business on WhatsApp after being invited to, so the
    /// consent is to be messaged there - and the campaign's own messages are promotional, so Marketing is what lets them through the
    /// consent gate. It is recorded for WhatsApp only, with the inbound message as proof; it says nothing about SMS, email or any other channel.
    /// </summary>
    internal const ConsentScope AnsweredInvitationScope = ConsentScope.Marketing;

    /// <summary>The OptInSource written when an inbound WhatsApp message answers an SMS invitation.</summary>
    internal const string ConsentSource = "WhatsAppReplyToSmsInvitation";

    private readonly IApplicationDbContext _context;
    private readonly IConsentSmsSender _sms;
    private readonly IDateTimeProvider _dateTime;
    private readonly ITenantContext _tenantContext;
    private readonly ITenantConfigOverrideProvider _tenantConfig;
    private readonly ICampaignSendService _campaignSend;
    private readonly IConsentPageGate _gate;
    private readonly IConsentWhatsAppStarter _starter;
    private readonly ITenantTimeZoneProvider _tenantTimeZone;
    private readonly ConsentPageOptions _options;
    private readonly ILogger<ConsentInvitationService> _logger;
    private readonly IQuotaLedgerService? _credits;

    public ConsentInvitationService(
        IApplicationDbContext context,
        IConsentSmsSender sms,
        IDateTimeProvider dateTime,
        ITenantContext tenantContext,
        ITenantConfigOverrideProvider tenantConfig,
        ICampaignSendService campaignSend,
        IConsentPageGate gate,
        IConsentWhatsAppStarter starter,
        ITenantTimeZoneProvider tenantTimeZone,
        IOptions<ConsentPageOptions> options,
        ILogger<ConsentInvitationService> logger,
        IQuotaLedgerService? credits = null)
    {
        _credits = credits;
        _context = context;
        _sms = sms;
        _dateTime = dateTime;
        _tenantContext = tenantContext;
        _tenantConfig = tenantConfig;
        _campaignSend = campaignSend;
        _gate = gate;
        _starter = starter;
        _tenantTimeZone = tenantTimeZone;
        _options = options.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------------------------------------
    // Sending
    // ---------------------------------------------------------------------------------------------

    public async Task<ConsentInvitationBatchResult> SendAsync(
        Guid campaignId, Guid? executionId, IReadOnlyCollection<Guid> customerIds, CancellationToken cancellationToken = default)
    {
        if (customerIds.Count == 0)
            return ConsentInvitationBatchResult.Empty;

        var tenantId = _tenantContext.TenantId ?? throw new InvalidOperationException("Consent invitations are sent on behalf of a tenant.");
        var customers = await _context.Customers.Where(c => customerIds.Contains(c.Id)).ToListAsync(cancellationToken);
        var now = _dateTime.UtcNow;

        // Asked once for the whole batch, before any SMS. A page that was valid when discovery started may not be now.
        var readiness = await _gate.EvaluateAsync(tenantId, cancellationToken);

        // Someone who said "No" to this business is not asked again by a later campaign.
        var declined = (await _context.ConsentInvitations.AsNoTracking()
                .Where(i => customerIds.Contains(i.CustomerId) && i.DecisionStatus == ConsentDecisionStatus.NotInterested)
                .Select(i => i.CustomerId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var details = new List<string>();
        int sent = 0, failed = 0, skipped = 0;
        var held = false;

        foreach (var customer in customers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var skipReason = SkipReason(customer);
            if (skipReason is null && declined.Contains(customer.Id))
                skipReason = "The customer already declined WhatsApp messages from this business.";
            if (skipReason is null)
                skipReason = ConsentSmsMessage.CheckNumber(customer.PhoneNumberE164);

            var key = KeyFor(tenantId, customer.Id, campaignId);
            if (skipReason is null && await _context.ConsentInvitations.AnyAsync(i => i.IdempotencyKey == key, cancellationToken))
                skipReason = "An invitation was already sent for this campaign.";

            if (skipReason is not null)
            {
                skipped++;
                details.Add($"{customer.PhoneNumberE164}: {skipReason}");
                // An already-sent invitation is the idempotent no-op, not an event worth a second line on the history.
                if (!skipReason.StartsWith("An invitation was already sent", StringComparison.Ordinal))
                    AddHistory(customer, CustomerHistoryEventTypes.SmsSkipped, null, null, skipReason, now, campaignId, executionId);
                continue;
            }

            var invitation = new ConsentInvitation
            {
                TenantId = tenantId,
                CustomerId = customer.Id,
                CampaignId = campaignId,
                ExecutionId = executionId,
                IdempotencyKey = key,
                Status = ConsentInvitationStatus.Pending,
                DecisionStatus = ConsentDecisionStatus.Pending,
                ToPhoneE164 = customer.PhoneNumberE164,
                // The text and link are made when the message is actually sent, with a fresh token; until then there is nothing to show.
                Body = string.Empty,
                WhatsAppLink = string.Empty,
                CorrelationId = Guid.NewGuid().ToString("N")
            };

            // Reserved BEFORE the provider is called: if the process dies after the call, the row exists and a rerun skips the customer
            // rather than texting them twice. A racing writer loses on the unique key.
            _context.ConsentInvitations.Add(invitation);
            AddHistory(customer, CustomerHistoryEventTypes.SmsQueued, null, ConsentInvitationStatus.Pending.ToString(),
                "Consent invitation queued.", now, campaignId, executionId, correlationId: invitation.CorrelationId);
            var lostRace = false;
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Awaiting is not allowed in a catch filter, so the check happens here: only a lost race on the unique key is swallowed.
                lostRace = await LostRaceAsync(key, cancellationToken);
                if (!lostRace)
                    throw;
            }

            if (lostRace)
            {
                skipped++;
                details.Add($"{customer.PhoneNumberE164}: An invitation was already sent for this campaign.");
                continue;
            }

            switch (await AttemptAsync(invitation, customer, readiness, now, cancellationToken))
            {
                case AttemptResult.Sent:
                    sent++;
                    break;
                case AttemptResult.Held:
                    held = true;
                    skipped++;
                    details.Add($"{customer.PhoneNumberE164}: Held - {readiness.Reason}");
                    break;
                default:
                    failed++;
                    break;
            }
        }

        // The discovery is already paid for and its customers kept; the tenant hears that their messages are waiting for the page.
        if (held)
            await _gate.NotifyAsync(tenantId, readiness, cancellationToken);

        return new ConsentInvitationBatchResult(sent, failed, skipped, details);
    }

    public async Task<int> RetryDueAsync(CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;
        var tried = 0;
        ConsentPageReadiness? readiness = null;

        // 1. Invitations held because the consent page was not ready. Released only when it is, and without a new discovery: the leads
        //    are already in the tenant's list and already paid for.
        var held = await _context.ConsentInvitations
            .Where(i => i.HeldForConsentPage && i.Status == ConsentInvitationStatus.Pending && i.ConsentRecordedAtUtc == null)
            .OrderBy(i => i.CreatedAt)
            .Take(50)
            .ToListAsync(cancellationToken);

        foreach (var invitation in held)
        {
            readiness ??= await _gate.EvaluateAsync(invitation.TenantId, cancellationToken);
            if (!readiness.IsReady)
                break;

            var customer = await _context.Customers.FirstOrDefaultAsync(c => c.Id == invitation.CustomerId, cancellationToken);
            if (!await IsStillWantedAsync(invitation, customer, cancellationToken))
                continue;

            await AttemptAsync(invitation, customer!, readiness, now, cancellationToken);
            tried++;
        }

        // 2. Invitations the SMS provider turned away earlier.
        var due = await _context.ConsentInvitations
            .Where(i => i.Status == ConsentInvitationStatus.Failed && i.NextAttemptAt != null && i.NextAttemptAt <= now
                        && i.ConsentRecordedAtUtc == null && i.AttemptCount < ConsentSmsMessage.MaxAttempts)
            .OrderBy(i => i.NextAttemptAt)
            .Take(50)
            .ToListAsync(cancellationToken);

        foreach (var invitation in due)
        {
            var customer = await _context.Customers.FirstOrDefaultAsync(c => c.Id == invitation.CustomerId, cancellationToken);
            if (!await IsStillWantedAsync(invitation, customer, cancellationToken))
                continue;

            readiness ??= await _gate.EvaluateAsync(invitation.TenantId, cancellationToken);
            await AttemptAsync(invitation, customer!, readiness, now, cancellationToken);
            tried++;
        }

        // 3. Consents that were granted but whose WhatsApp conversation did not start (provider down, number disconnected). The consent stands.
        //    The starter either starts it (when no message exists yet), or notes that the campaign pipeline sent - or is retrying - the message
        //    it already holds. Its claim and the pipeline's idempotency key keep the first message from going out twice.
        var unstarted = await _context.ConsentInvitations
            .Where(i => i.DecisionStatus == ConsentDecisionStatus.Granted && i.WhatsAppInitiation == WhatsAppInitiationStatus.Failed)
            .OrderBy(i => i.DecisionAtUtc)
            .Take(50)
            .ToListAsync(cancellationToken);

        foreach (var invitation in unstarted)
        {
            if (await _starter.StartAsync(invitation, cancellationToken))
                tried++;
        }

        return tried;
    }

    /// <summary>False, having closed the invitation, when consent was given or withdrawn, the customer declined, or the customer is gone.</summary>
    private async Task<bool> IsStillWantedAsync(ConsentInvitation invitation, Customer? customer, CancellationToken cancellationToken)
    {
        string? reason = null;
        if (customer is null)
            reason = "The customer no longer exists.";
        else if (customer.OptInStatus is OptInStatus.OptedOut or OptInStatus.OptedIn)
            reason = $"Not retried: the customer is {customer.OptInStatus}.";
        else if (invitation.DecisionStatus is not (ConsentDecisionStatus.Pending or ConsentDecisionStatus.LinkSent))
            reason = $"Not retried: the customer's answer is {invitation.DecisionStatus}.";

        if (reason is null)
            return true;

        invitation.NextAttemptAt = null;
        invitation.HeldForConsentPage = false;
        invitation.Status = ConsentInvitationStatus.Failed;
        invitation.FailureReason = reason;
        await _context.SaveChangesAsync(cancellationToken);
        return false;
    }

    private enum AttemptResult { Sent, Failed, Held }

    /// <summary>
    /// One try at one reserved invitation. Checks the consent page again first - it can be unpublished between discovery and now - and if it
    /// is not ready, sends nothing and keeps the invitation held. Otherwise makes a fresh link and sends it.
    /// </summary>
    private async Task<AttemptResult> AttemptAsync(
        ConsentInvitation invitation, Customer customer, ConsentPageReadiness readiness, DateTime now, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady)
        {
            if (!invitation.HeldForConsentPage)
            {
                invitation.HeldForConsentPage = true;
                AddHistory(customer, CustomerHistoryEventTypes.SmsSkipped, invitation.Status.ToString(), "Held",
                    $"The consent SMS was not sent: {readiness.Reason} It will be sent once the WhatsApp Consent Page is published. No new discovery is needed.",
                    now, invitation.CampaignId, invitation.ExecutionId, correlationId: invitation.CorrelationId);
                await _context.SaveChangesAsync(cancellationToken);
            }

            return AttemptResult.Held;
        }

        // A fresh secret for every attempt: the stored copy of the text has the token taken out, so a retry has to make a new one.
        var token = ConsentLinkToken.Generate();
        var link = ConsentSmsMessage.BuildLink(_options.PublicBaseUrl!, token);
        var body = ConsentSmsMessage.BuildBody(customer.FirstName, readiness.Live!.BusinessName, readiness.Live.ProductLabel, link);

        var problem = ConsentSmsMessage.Preflight(invitation.ToPhoneE164, body, link);
        if (problem is not null)
        {
            invitation.AttemptCount++;
            MarkFailed(invitation, customer, problem, transient: false, now);
            await _context.SaveChangesAsync(cancellationToken);
            return AttemptResult.Failed;
        }

        invitation.HeldForConsentPage = false;
        invitation.TokenHash = ConsentLinkToken.Hash(token);
        invitation.TokenExpiresAtUtc = now.AddDays(await WindowDaysAsync(invitation.CampaignId, cancellationToken));
        invitation.Body = ConsentSmsMessage.Redact(body, token);
        invitation.WhatsAppLink = ConsentSmsMessage.Redact(link, token);

        ConsentSmsSendResult result;
        try
        {
            var variables = ConsentSmsMessage.BuildVariables(customer.FirstName, readiness.Live.BusinessName, readiness.Live.ProductLabel, link);
            result = await _sms.SendAsync(new ConsentSmsRequest(invitation.ToPhoneE164, body, invitation.IdempotencyKey, variables), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "SMS provider call failed for consent invitation {InvitationId}", invitation.Id);
            result = new ConsentSmsSendResult(false, null, $"The SMS provider could not be reached: {ex.Message}", Transient: true);
        }

        invitation.AttemptCount++;

        if (!result.Accepted)
        {
            MarkFailed(invitation, customer, result.FailureReason ?? "The SMS provider rejected the message.", result.Transient, now);
            await _context.SaveChangesAsync(cancellationToken);
            return AttemptResult.Failed;
        }

        var previous = invitation.Status.ToString();
        invitation.Status = ConsentInvitationStatus.Submitted;
        invitation.DecisionStatus = ConsentDecisionStatus.LinkSent;
        invitation.ProviderMessageId = result.ProviderMessageId;
        invitation.SubmittedAtUtc = now;
        invitation.FailureReason = null;
        invitation.NextAttemptAt = null;
        AddHistory(customer, CustomerHistoryEventTypes.SmsSubmitted, previous, ConsentInvitationStatus.Submitted.ToString(),
            "Handed to the SMS provider. Submitted is not delivered - delivery is confirmed by the provider's receipt.", now,
            invitation.CampaignId, invitation.ExecutionId, invitation.ProviderMessageId, invitation.CorrelationId);

        if (result.ImmediateReceipt is { } receipt)
            ApplyReceiptTo(invitation, customer, receipt.Status, now, receipt.Reason);

        await _context.SaveChangesAsync(cancellationToken);
        await ChargeAsync(invitation, result, $"consent-sms:{invitation.Id}:{invitation.AttemptCount}", "Consent SMS", cancellationToken);
        return AttemptResult.Sent;
    }

    /// <summary>
    /// Takes the tenant's credits for one SMS the provider accepted (CreditScenario.ConsentSms, priced on the Credit costs screen). The SMS
    /// has already gone, so this is best effort: a tenant short of credits is not charged and the send stands, and a failure is only logged.
    /// The simulator sends nothing, so it costs nothing. The key makes a repeat of the same attempt a no-op.
    /// </summary>
    private async Task ChargeAsync(ConsentInvitation invitation, ConsentSmsSendResult result, string operationKey, string note, CancellationToken cancellationToken)
    {
        if (_credits is null || result.Simulated)
            return;

        try
        {
            await _credits.ConsumeAsync(new ConsumeRequest(
                invitation.TenantId, QuotaType.Credits, 1m, operationKey, "ConsentInvitation", invitation.Id.ToString(), note,
                Scenario: CreditScenario.ConsentSms), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not charge credits for consent SMS {OperationKey}", operationKey);
        }
    }

    private void MarkFailed(ConsentInvitation invitation, Customer customer, string reason, bool transient, DateTime now)
    {
        var previous = invitation.Status.ToString();
        invitation.Status = ConsentInvitationStatus.Failed;
        invitation.FailureReason = reason;
        invitation.NextAttemptAt = transient ? ConsentSmsMessage.NextAttemptAfter(invitation.AttemptCount, now) : null;

        var retryNote = invitation.NextAttemptAt is { } next ? $" It will be tried again after {next:yyyy-MM-dd HH:mm} UTC." : " It will not be tried again.";
        AddHistory(customer, CustomerHistoryEventTypes.SmsFailed, previous, ConsentInvitationStatus.Failed.ToString(),
            $"{reason}{retryNote}", now, invitation.CampaignId, invitation.ExecutionId, invitation.ProviderMessageId, invitation.CorrelationId);
    }

    // ---------------------------------------------------------------------------------------------
    // Reminders and "No response"
    // ---------------------------------------------------------------------------------------------

    /// <summary>How many days the customer has to answer: the default, cut to the campaign's own length when it is shorter (see <see cref="ConsentWindow"/>).</summary>
    private async Task<int> WindowDaysAsync(Guid? campaignId, CancellationToken cancellationToken)
    {
        if (campaignId is not { } id)
            return _options.TokenLifetimeDays;

        var delays = await _context.CampaignSteps.AsNoTracking()
            .Where(s => s.CampaignId == id && s.IsActive)
            .Select(s => s.DelayDaysAfterPrevious)
            .ToListAsync(cancellationToken);
        return ConsentWindow.Days(_options.TokenLifetimeDays, delays);
    }

    public async Task<IReadOnlyList<Guid>> GetTenantsWithOpenInvitationsAsync(CancellationToken cancellationToken = default) =>
        await _context.ConsentInvitations.IgnoreQueryFilters().AsNoTracking()
            .Where(i => i.DecisionStatus == ConsentDecisionStatus.LinkSent && i.ConsentRecordedAtUtc == null && i.TokenHash != null)
            .Select(i => i.TenantId)
            .Distinct()
            .Take(500)
            .ToListAsync(cancellationToken);

    public async Task<ConsentReminderRunResult> ProcessRemindersAsync(CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;
        var expired = await MarkNoResponseAsync(now, cancellationToken);

        var tenantId = _tenantContext.TenantId;
        if (tenantId is null)
            return new ConsentReminderRunResult(0, 0, 0, expired);

        // Always the profile's own choice; a tenant that never turned reminders on has none sent.
        var profile = await _context.LeadDiscoveryProfiles.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.ConsentSmsEnabled && p.ConsentReminderEnabled)
            .Select(p => new { p.ConsentReminderFirstDays, p.ConsentReminderSecondDays })
            .FirstOrDefaultAsync(cancellationToken);
        if (profile is null)
            return new ConsentReminderRunResult(0, 0, 0, expired);

        // Nothing goes to a phone at night: outside the tenant's daytime hours the reminders simply wait for the next hour inside them.
        var localHour = (await _tenantTimeZone.GetLocalNowAsync(cancellationToken)).Hour;
        if (localHour < ConsentReminderPolicy.SendWindowStartHour || localHour >= ConsentReminderPolicy.SendWindowEndHour)
            return new ConsentReminderRunResult(0, 0, 0, expired);

        var readiness = await _gate.EvaluateAsync(tenantId.Value, cancellationToken);
        if (!readiness.IsReady)
            return new ConsentReminderRunResult(0, 0, 0, expired);

        var open = await _context.ConsentInvitations
            .Where(i => i.DecisionStatus == ConsentDecisionStatus.LinkSent && i.ConsentRecordedAtUtc == null && i.TokenHash != null
                        && i.SubmittedAtUtc != null && i.ReminderCount < ConsentSmsMessage.MaxReminders
                        && i.TokenExpiresAtUtc != null && i.TokenExpiresAtUtc > now)
            .OrderBy(i => i.SubmittedAtUtc)
            .Take(100)
            .ToListAsync(cancellationToken);

        int sent = 0, failed = 0, skipped = 0;
        foreach (var invitation in open)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The day this reminder is due, counted from the invitation. A second reminder that is not set, or one that would fall after the
            // link has closed, is never sent.
            var dueAfterDays = invitation.ReminderCount == 0 ? profile.ConsentReminderFirstDays : profile.ConsentReminderSecondDays;
            if (dueAfterDays is not { } days)
                continue;
            var dueAt = invitation.SubmittedAtUtc!.Value.AddDays(days);
            if (dueAt > now)
                continue;
            if (dueAt >= invitation.TokenExpiresAtUtc!.Value)
            {
                skipped++;
                continue;
            }

            var customer = await _context.Customers.FirstOrDefaultAsync(c => c.Id == invitation.CustomerId, cancellationToken);
            if (customer is null || customer.OptInStatus is OptInStatus.OptedOut or OptInStatus.OptedIn)
            {
                skipped++;
                continue;
            }

            if (await SendReminderAsync(invitation, customer, readiness, now, cancellationToken))
                sent++;
            else
                failed++;
        }

        return new ConsentReminderRunResult(sent, failed, skipped, expired);
    }

    /// <summary>
    /// One reminder SMS, with a fresh link (the earlier one stops working: only the newest secret is kept). The invitation's own expiry is never
    /// moved, so a reminder can never stretch the window. Counted whether or not the provider takes it, so a provider that is down cannot make
    /// this repeat every hour.
    /// </summary>
    private async Task<bool> SendReminderAsync(
        ConsentInvitation invitation, Customer customer, ConsentPageReadiness readiness, DateTime now, CancellationToken cancellationToken)
    {
        var number = invitation.ReminderCount + 1;
        var token = ConsentLinkToken.Generate();
        var link = ConsentSmsMessage.BuildLink(_options.PublicBaseUrl!, token);
        var body = ConsentSmsMessage.BuildReminderBody(customer.FirstName, readiness.Live!.BusinessName, readiness.Live.ProductLabel, link);

        var problem = ConsentSmsMessage.Preflight(invitation.ToPhoneE164, body, link);
        invitation.ReminderCount = number;
        invitation.LastReminderAtUtc = now;
        if (problem is not null)
        {
            invitation.FailureReason = problem;
            AddHistory(customer, CustomerHistoryEventTypes.SmsFailed, null, null, $"Reminder {number} was not sent: {problem}", now,
                invitation.CampaignId, invitation.ExecutionId, correlationId: invitation.CorrelationId);
            await _context.SaveChangesAsync(cancellationToken);
            return false;
        }

        ConsentSmsSendResult result;
        try
        {
            // The key carries the reminder number, so the provider never sees it as a repeat of the invitation.
            var variables = ConsentSmsMessage.BuildVariables(customer.FirstName, readiness.Live.BusinessName, readiness.Live.ProductLabel, link);
            result = await _sms.SendAsync(
                new ConsentSmsRequest(invitation.ToPhoneE164, body, $"{invitation.IdempotencyKey}:reminder:{number}", variables, IsReminder: true), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "SMS provider call failed for consent reminder {InvitationId}", invitation.Id);
            result = new ConsentSmsSendResult(false, null, $"The SMS provider could not be reached: {ex.Message}", Transient: true);
        }

        if (!result.Accepted)
        {
            var reason = result.FailureReason ?? "The SMS provider rejected the message.";
            invitation.FailureReason = reason;
            AddHistory(customer, CustomerHistoryEventTypes.SmsFailed, null, null, $"Reminder {number} was not sent: {reason}", now,
                invitation.CampaignId, invitation.ExecutionId, correlationId: invitation.CorrelationId);
            await _context.SaveChangesAsync(cancellationToken);
            return false;
        }

        // Only the newest link is valid from here on; the stored text has the secret taken out, as for the invitation.
        invitation.TokenHash = ConsentLinkToken.Hash(token);
        invitation.Body = ConsentSmsMessage.Redact(body, token);
        invitation.WhatsAppLink = ConsentSmsMessage.Redact(link, token);
        invitation.FailureReason = null;
        AddHistory(customer, CustomerHistoryEventTypes.SmsSubmitted, null, null,
            $"Reminder {number} of {ConsentSmsMessage.MaxReminders} handed to the SMS provider, with a fresh consent link.", now,
            invitation.CampaignId, invitation.ExecutionId, result.ProviderMessageId, invitation.CorrelationId);
        await _context.SaveChangesAsync(cancellationToken);
        await ChargeAsync(invitation, result, $"consent-sms:{invitation.Id}:reminder:{number}", $"Consent SMS reminder {number}", cancellationToken);
        return true;
    }

    /// <summary>Invitations whose link ran out with no answer: marked Expired, so the customer shows as "No response". Nothing more is sent.</summary>
    private async Task<int> MarkNoResponseAsync(DateTime now, CancellationToken cancellationToken)
    {
        var lapsed = await _context.ConsentInvitations
            .Where(i => i.DecisionStatus == ConsentDecisionStatus.LinkSent && i.ConsentRecordedAtUtc == null
                        && i.TokenExpiresAtUtc != null && i.TokenExpiresAtUtc <= now)
            .OrderBy(i => i.TokenExpiresAtUtc)
            .Take(200)
            .ToListAsync(cancellationToken);
        if (lapsed.Count == 0)
            return 0;

        var customerIds = lapsed.Select(i => i.CustomerId).ToList();
        var customers = await _context.Customers.Where(c => customerIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
        foreach (var invitation in lapsed)
        {
            invitation.DecisionStatus = ConsentDecisionStatus.Expired;
            if (customers.TryGetValue(invitation.CustomerId, out var customer))
                AddHistory(customer, CustomerHistoryEventTypes.ConsentExpired, ConsentDecisionStatus.LinkSent.ToString(), ConsentDecisionStatus.Expired.ToString(),
                    "No response: the consent link expired before the customer answered.", now, invitation.CampaignId, invitation.ExecutionId,
                    correlationId: invitation.CorrelationId);
        }

        await _context.SaveChangesAsync(cancellationToken);
        return lapsed.Count;
    }

    // ---------------------------------------------------------------------------------------------
    // Delivery receipts
    // ---------------------------------------------------------------------------------------------

    public async Task<bool> ApplyReceiptAsync(
        string providerMessageId, ConsentInvitationStatus status, DateTime atUtc, string? reason, CancellationToken cancellationToken = default)
    {
        if (status is not (ConsentInvitationStatus.Delivered or ConsentInvitationStatus.Failed) || string.IsNullOrWhiteSpace(providerMessageId))
            return false;

        // The receipt endpoint is anonymous and has no tenant yet: the invitation says whose it is. Looked up across tenants on purpose,
        // by the provider's own id, and only then does the tenant become the ambient one for everything written below.
        var invitation = await _context.ConsentInvitations.IgnoreQueryFilters()
            .FirstOrDefaultAsync(i => i.ProviderMessageId == providerMessageId, cancellationToken);
        if (invitation is null)
            return false;

        _tenantContext.SetTenant(invitation.TenantId);
        var customer = await _context.Customers.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.Id == invitation.CustomerId && c.TenantId == invitation.TenantId, cancellationToken);
        if (customer is null)
            return false;

        var changed = ApplyReceiptTo(invitation, customer, status, atUtc, reason);
        if (changed)
            await _context.SaveChangesAsync(cancellationToken);
        return changed;
    }

    /// <summary>Moves the invitation along a receipt, never backwards and never twice. Delivered is final; a Failed receipt only counts while
    /// the SMS has not been confirmed delivered.</summary>
    private bool ApplyReceiptTo(ConsentInvitation invitation, Customer customer, ConsentInvitationStatus status, DateTime at, string? reason)
    {
        if (invitation.Status == status || invitation.Status == ConsentInvitationStatus.Delivered)
            return false;

        var previous = invitation.Status.ToString();
        if (status == ConsentInvitationStatus.Delivered)
        {
            invitation.Status = ConsentInvitationStatus.Delivered;
            invitation.DeliveredAtUtc = at;
            invitation.FailureReason = null;
            invitation.NextAttemptAt = null;
            AddHistory(customer, CustomerHistoryEventTypes.SmsDelivered, previous, ConsentInvitationStatus.Delivered.ToString(),
                "The provider confirmed the SMS reached the customer's phone.", at, invitation.CampaignId, invitation.ExecutionId,
                invitation.ProviderMessageId, invitation.CorrelationId);
            return true;
        }

        // Reported undelivered: a failure the provider found after accepting it. Retried within the budget like any other.
        MarkFailed(invitation, customer, reason ?? "The provider reported the SMS undelivered.", transient: true, at);
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // The customer's answer
    // ---------------------------------------------------------------------------------------------

    public async Task<ConsentReplyOutcome> HandleInboundMessageAsync(
        Customer customer, InboundConsentMessage message, CancellationToken cancellationToken = default)
    {
        // An opted-out customer is never turned back into an opted-in one by a reply; that needs a fresh, deliberate opt-in.
        if (customer.OptInStatus == OptInStatus.OptedOut)
            return ConsentReplyOutcome.None;

        // The invitation this message answers: one that was actually sent and has not been answered yet. The customer's reply is what
        // proves it reached them, so Submitted, Delivered and even a Failed-by-receipt one all count.
        var invitation = await _context.ConsentInvitations
            .Where(i => i.CustomerId == customer.Id && i.SubmittedAtUtc != null && i.ConsentRecordedAtUtc == null
                        // A consent-page invitation is answered on the page. A WhatsApp message from someone who was sent that link is not their answer.
                        && i.TokenHash == null)
            .OrderByDescending(i => i.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (invitation is null)
            return ConsentReplyOutcome.None;

        var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);
        var windowEnds = message.TimestampUtc.AddHours(options.CustomerServiceWindowHours);
        var correlationId = invitation.CorrelationId;

        AddHistory(customer, CustomerHistoryEventTypes.ConversationStarted, null, null,
            $"The customer started a WhatsApp conversation by messaging the business first. Customer service window open until {windowEnds:yyyy-MM-dd HH:mm} UTC.",
            message.TimestampUtc, invitation.CampaignId, invitation.ExecutionId, message.WhatsAppMessageId, correlationId);

        var consentRecorded = false;
        if (customer.OptInStatus != OptInStatus.OptedIn)
        {
            var previous = customer.OptInStatus.ToString();
            customer.OptInStatus = OptInStatus.OptedIn;
            customer.OptInTimestamp = message.TimestampUtc;
            customer.OptInSource = ConsentSource;
            customer.OptInProof = $"WhatsApp message {message.WhatsAppMessageId}, received in reply to the SMS invitation {invitation.Id}";
            customer.OptInScope = AnsweredInvitationScope;
            customer.OptOutTimestamp = null;
            consentRecorded = true;

            AddHistory(customer, CustomerHistoryEventTypes.ConsentRecorded, previous, OptInStatus.OptedIn.ToString(),
                $"Explicit WhatsApp opt-in. Evidence: inbound message {message.WhatsAppMessageId} at {message.TimestampUtc:yyyy-MM-dd HH:mm:ss} UTC, " +
                $"source {ConsentSource}, scope {AnsweredInvitationScope}, tenant {customer.TenantId}, in reply to SMS invitation {invitation.Id}. " +
                "Covers WhatsApp messaging from this business only.",
                message.TimestampUtc, invitation.CampaignId, invitation.ExecutionId, message.WhatsAppMessageId, correlationId);
        }

        invitation.ConsentRecordedAtUtc = message.TimestampUtc;
        invitation.ConsentMessageId = message.WhatsAppMessageId;
        await _context.SaveChangesAsync(cancellationToken);

        // Consent is on record; now the campaign's first message, once. It goes through the normal pipeline, so every sending rule
        // still applies and a duplicate is impossible (see SendFirstMessageAsync).
        FirstMessageOutcome? firstMessage = null;
        if (invitation.CampaignId is { } campaignId)
        {
            var member = await _context.CampaignCustomers
                .FirstOrDefaultAsync(cc => cc.CampaignId == campaignId && cc.CustomerId == customer.Id, cancellationToken);
            if (member is not null)
            {
                firstMessage = await _campaignSend.SendFirstMessageAsync(member.Id, cancellationToken);
                _logger.LogInformation(
                    "Customer {CustomerId} answered consent invitation {InvitationId}; first message: {Status}",
                    customer.Id, invitation.Id, firstMessage.Status);
            }
        }

        return new ConsentReplyOutcome(true, consentRecorded, firstMessage);
    }

    // ---------------------------------------------------------------------------------------------

    /// <summary>Why this customer should not get an invitation, or null when they should.</summary>
    private static string? SkipReason(Customer customer) => customer.OptInStatus switch
    {
        OptInStatus.OptedOut => "The customer has opted out.",
        OptInStatus.OptedIn => "The customer has already opted in, so no invitation is needed.",
        _ => null
    };

    private static string KeyFor(Guid tenantId, Guid customerId, Guid campaignId) => $"{tenantId:N}:{customerId:N}:{campaignId:N}";

    private async Task<bool> LostRaceAsync(string key, CancellationToken cancellationToken)
    {
        _context.ResetChangeTracker();
        return await _context.ConsentInvitations.AnyAsync(i => i.IdempotencyKey == key, cancellationToken);
    }

    private void AddHistory(
        Customer customer, string eventType, string? previousStatus, string? newStatus, string? reason, DateTime at,
        Guid? campaignId, Guid? executionId, string? providerReference = null, string? correlationId = null)
    {
        _context.CustomerHistoryEvents.Add(new CustomerHistoryEvent
        {
            TenantId = customer.TenantId,
            CustomerId = customer.Id,
            EventType = eventType,
            OccurredAtUtc = at,
            PreviousStatus = previousStatus,
            NewStatus = newStatus,
            Reason = reason,
            CampaignId = campaignId,
            ExecutionId = executionId,
            CorrelationId = correlationId,
            ProviderReference = providerReference
        });
    }
}
