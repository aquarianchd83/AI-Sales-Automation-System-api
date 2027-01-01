using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Billing;
using WhatsAppSalesAutomation.Application.Common;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Campaigns;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Options;
using WhatsAppSalesAutomation.Application.Compliance;
using WhatsAppSalesAutomation.Application.Conversations;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Application.Quota;
using WhatsAppSalesAutomation.Application.SendIssues;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Messaging;

/// <summary>
/// The idempotent campaign send pipeline. Every send is guarded three ways: an application-level
/// existence check on the idempotency key before insert, the key's unique DB index as the race-proof
/// backstop, and <c>[DisableConcurrentExecution]</c> on the Hangfire jobs that call this so two ticks
/// of the same job never overlap.
///
/// Known limitation, stated rather than hidden: the window between "Message row saved as Queued" and
/// "WhatsApp API call returns" is not crash-safe against a double send. If the process dies in that
/// window after WhatsApp actually accepted the message, our own idempotency key correctly prevents a
/// second Message row, but <see cref="RetryFailedSendsAsync"/> will still retry the stuck Queued row
/// and could send a second WhatsApp message for it. True dedup on WhatsApp's side needs a
/// client-supplied idempotency key, which Meta's template send API does not offer, or delivery
/// confirmation via status webhooks - Phase 4. The staleness threshold below only narrows the window;
/// it does not close it.
/// </summary>
public class CampaignSendService : ICampaignSendService
{
    /// <summary>How long a Message may sit at Queued before the retry job treats it as stuck rather
    /// than "still in flight" - see the class remarks.</summary>
    private static readonly TimeSpan StaleQueuedThreshold = TimeSpan.FromMinutes(10);

    private readonly IApplicationDbContext _context;
    private readonly IMediaStorageService? _mediaStorage;
    private readonly IWhatsAppService _whatsApp;
    private readonly IDateTimeProvider _dateTime;
    private readonly IConversationService _conversations;
    private readonly ITenantContext _tenantContext;
    private readonly ITemplateSendPolicy? _templatePolicy;
    private readonly IQuotaGate _quota;
    private readonly ITenantConfigOverrideProvider _tenantConfig;
    private readonly ITenantTimeZoneProvider _tenantTimeZone;
    private readonly ILogger<CampaignSendService> _logger;
    private readonly ISendIssueLog? _issues;

    private readonly WhatsAppSalesAutomation.Application.Platform.IProviderAlertService? _providerAlerts;

    public CampaignSendService(
        IApplicationDbContext context,
        IWhatsAppService whatsApp,
        IDateTimeProvider dateTime,
        IConversationService conversations,
        ITenantContext tenantContext,
        IQuotaGate quota,
        ITenantConfigOverrideProvider tenantConfig,
        ITenantTimeZoneProvider tenantTimeZone,
        ILogger<CampaignSendService> logger,
        IMediaStorageService? mediaStorage = null,
        ITemplateSendPolicy? templatePolicy = null,
        ISendIssueLog? issues = null,
        WhatsAppSalesAutomation.Application.Platform.IProviderAlertService? providerAlerts = null)
    {
        _providerAlerts = providerAlerts;
        _issues = issues;
        _templatePolicy = templatePolicy;
        _context = context;
        _mediaStorage = mediaStorage;
        _whatsApp = whatsApp;
        _dateTime = dateTime;
        _conversations = conversations;
        _tenantContext = tenantContext;
        _quota = quota;
        _tenantConfig = tenantConfig;
        _tenantTimeZone = tenantTimeZone;
        _logger = logger;
    }

    public async Task<SendRunResult> ProcessInitialSendsAsync(Guid? campaignId = null, CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;

        // ScheduledStartAt is a real instant (UTC), so "is it due yet" is a plain comparison with now. A campaign whose time
        // passed more than the grace period ago is "missed": the job leaves it alone and the tenant decides (Start now or a
        // new time) - see CampaignScheduling.MissedStartGrace. Only a campaign still in Scheduled is promoted, so a second
        // run (retry, overlapping tick) finds nothing left to start and cannot start it twice.
        var oldestStillOnTime = now - CampaignScheduling.MissedStartGrace;
        var dueToStartQuery = _context.Campaigns
            .Where(c => c.Status == CampaignStatus.Scheduled && c.ScheduledStartAt != null
                && c.ScheduledStartAt <= now && c.ScheduledStartAt >= oldestStillOnTime);
        if (campaignId is { } scopeToStart)
            dueToStartQuery = dueToStartQuery.Where(c => c.Id == scopeToStart);

        // Plain load-and-save rather than ExecuteUpdateAsync: that extension lives in
        // Microsoft.EntityFrameworkCore.Relational, which Application deliberately does not
        // reference (the SQL Server/relational provider stays in Infrastructure). The number of
        // Scheduled campaigns due at any one tick is small, so this costs nothing in practice.
        var dueToStart = await dueToStartQuery.ToListAsync(cancellationToken);

        if (dueToStart.Count > 0)
        {
            foreach (var due in dueToStart)
            {
                due.Status = CampaignStatus.Running;
                due.StartedAt ??= now;
            }

            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Promoted {Count} scheduled campaign(s) to Running", dueToStart.Count);
        }

        var runningCampaigns = _context.Campaigns.Where(c => c.Status == CampaignStatus.Running);
        if (campaignId is { } scopeToSend)
            runningCampaigns = runningCampaigns.Where(c => c.Id == scopeToSend);

        // Resolved once per tick, not once per DI scope - merges this tenant's Messaging:* overrides,
        // if any, over the platform default (TenantJobRunner already sets the ambient tenant for this
        // whole scope before CampaignSendService is resolved). Passed down to ProcessOneAsync rather
        // than re-resolved per candidate.
        var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);

        var candidates = await _context.CampaignCustomers
            .Where(cc => cc.Status == CampaignCustomerStatus.Pending || cc.Status == CampaignCustomerStatus.WaitingForContent)
            .Join(runningCampaigns, cc => cc.CampaignId, c => c.Id, (cc, c) => cc)
            .OrderBy(cc => cc.CreatedAt)
            .Take(options.MaxSendsPerRun)
            .Select(cc => cc.Id)
            .ToListAsync(cancellationToken);

        var result = SendRunResult.Empty;
        foreach (var ccId in candidates)
            result = Add(result, await ProcessOneAsync(ccId, fromStepNumber: 0, now, options, cancellationToken));

        return result;
    }

    public async Task<SendRunResult> ProcessFollowUpsAsync(Guid? campaignId = null, CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;

        var runningCampaigns = _context.Campaigns.Where(c => c.Status == CampaignStatus.Running);
        if (campaignId is { } scopeTo)
            runningCampaigns = runningCampaigns.Where(c => c.Id == scopeTo);

        var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);

        var due = await _context.CampaignCustomers
            .Where(cc => cc.Status == CampaignCustomerStatus.AwaitingResponse && cc.NextFollowUpDueAt != null && cc.NextFollowUpDueAt <= now)
            .Join(runningCampaigns, cc => cc.CampaignId, c => c.Id, (cc, c) => cc)
            .OrderBy(cc => cc.NextFollowUpDueAt)
            .Take(options.MaxSendsPerRun)
            .Select(cc => new { cc.Id, cc.CurrentStepNumber })
            .ToListAsync(cancellationToken);

        var result = SendRunResult.Empty;
        foreach (var item in due)
            result = Add(result, await ProcessOneAsync(item.Id, item.CurrentStepNumber + 1, now, options, cancellationToken));

        return result;
    }

    public async Task<FirstMessageOutcome> SendFirstMessageAsync(Guid campaignCustomerId, CancellationToken cancellationToken = default)
    {
        var member = await _context.CampaignCustomers.AsNoTracking().FirstOrDefaultAsync(cc => cc.Id == campaignCustomerId, cancellationToken);
        if (member is null)
            return new FirstMessageOutcome(FirstMessageStatus.Held, "The customer is not in the campaign.");

        // Past the first message already (or finished): nothing to send, and certainly not a second first message.
        if (member.Status is not (CampaignCustomerStatus.Pending or CampaignCustomerStatus.WaitingForContent) || member.CurrentStepNumber >= 0)
            return new FirstMessageOutcome(FirstMessageStatus.AlreadyProcessed, $"Already {member.Status}.");

        var now = _dateTime.UtcNow;
        var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);
        var result = await ProcessOneAsync(campaignCustomerId, fromStepNumber: 0, now, options, cancellationToken);

        // ProcessOneAsync reports counts only, so read where the member ended up.
        var after = await _context.CampaignCustomers.AsNoTracking().FirstAsync(cc => cc.Id == campaignCustomerId, cancellationToken);
        if (after.Status == CampaignCustomerStatus.WaitingForContent)
            return new FirstMessageOutcome(FirstMessageStatus.WaitingForContent, after.StoppedReason);
        if (after.CurrentStepNumber >= 0)
            return new FirstMessageOutcome(FirstMessageStatus.Sent);
        if (result.Failed > 0)
            return new FirstMessageOutcome(FirstMessageStatus.Failed, "The send was rejected; it is retried automatically.");
        return new FirstMessageOutcome(FirstMessageStatus.Held, "A sending rule is holding it (campaign not running yet, daily limit, quota or consent); the scheduled send will pick it up.");
    }

    public async Task<SendRunResult> ForceNextStepAsync(Guid campaignId, IReadOnlyCollection<Guid>? customerIds, CancellationToken cancellationToken = default)
    {
        var campaign = await _context.Campaigns.FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw new NotFoundException(nameof(Campaign), campaignId);
        if (campaign.Status != CampaignStatus.Running)
            throw new ConflictException($"Campaign is {campaign.Status}; the next step can only be forced while it is Running.");

        var now = _dateTime.UtcNow;
        var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);

        var eligible = _context.CampaignCustomers.Where(cc =>
            cc.CampaignId == campaignId &&
            (cc.Status == CampaignCustomerStatus.Pending || cc.Status == CampaignCustomerStatus.WaitingForContent
                || cc.Status == CampaignCustomerStatus.AwaitingResponse));
        if (customerIds is { Count: > 0 })
            eligible = eligible.Where(cc => customerIds.Contains(cc.CustomerId));

        var targets = await eligible
            .OrderBy(cc => cc.NextFollowUpDueAt == null ? 0 : 1)
            .ThenBy(cc => cc.NextFollowUpDueAt)
            .Take(options.MaxSendsPerRun)
            .Select(cc => new { cc.Id, cc.CurrentStepNumber })
            .ToListAsync(cancellationToken);

        // CurrentStepNumber is -1 until the Initial step goes out, so +1 is the Initial step for a Pending
        // customer and the next follow-up for one who is awaiting it - the same rule the scheduled jobs use,
        // minus their "is it due yet" selection.
        var result = SendRunResult.Empty;
        foreach (var target in targets)
            result = Add(result, await ProcessOneAsync(target.Id, target.CurrentStepNumber + 1, now, options, cancellationToken));

        return result;
    }

    public async Task<SendRunResult> ResendLastMessageAsync(Guid campaignId, Guid customerId, CancellationToken cancellationToken = default)
    {
        var campaign = await _context.Campaigns
            .Include(c => c.Steps).ThenInclude(s => s.StepMedia)
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw new NotFoundException(nameof(Campaign), campaignId);
        if (campaign.Status != CampaignStatus.Running)
            throw new ConflictException($"Campaign is {campaign.Status}; a message can only be sent again while it is Running.");

        var cc = await _context.CampaignCustomers.FirstOrDefaultAsync(x => x.CampaignId == campaignId && x.CustomerId == customerId, cancellationToken)
            ?? throw new NotFoundException(nameof(CampaignCustomer), customerId);

        var lastStepNumber = await _context.Messages.AsNoTracking()
            .Where(m => m.CampaignCustomerId == cc.Id && m.CampaignStepNumber != null && !m.IdempotencyKey.Contains(":resend:"))
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => m.CampaignStepNumber)
            .FirstOrDefaultAsync(cancellationToken) ?? cc.CurrentStepNumber;
        if (lastStepNumber < 0)
            return SendRunResult.SkippedBecause("This customer has not been sent any message yet, so there is nothing to send again. Use the fast-forward button to send their first message.");

        var step = campaign.Steps.FirstOrDefault(s => s.StepNumber == lastStepNumber);
        if (step is null)
            return SendRunResult.SkippedBecause("The message this customer received is no longer part of the campaign, so it cannot be sent again.");

        var customer = await _context.Customers.FirstOrDefaultAsync(c => c.Id == cc.CustomerId, cancellationToken);
        if (customer is null || customer.OptInStatus == OptInStatus.OptedOut)
            return SendRunResult.SkippedBecause("This customer has said they don't want messages (opted out), so nothing will be sent to them.");
        if (customer.OptInStatus is OptInStatus.PendingOptIn or OptInStatus.WaitingForConsent)
            return SendRunResult.SkippedBecause("This customer has not given permission (consent) yet, so the message cannot be sent.");

        var template = step.MessageTemplateId.HasValue
            ? await _context.MessageTemplates.FirstOrDefaultAsync(t => t.Id == step.MessageTemplateId, cancellationToken)
            : null;
        if (template is null || !_templatePolicy.CanSend(template))
            return SendRunResult.SkippedBecause("The WhatsApp template of this message is not approved right now, so it cannot be sent again. Check Message templates.");

        var gate = TemplateSendGate.Evaluate(customer, template.Category);
        if (!gate.Allowed)
            return SendRunResult.SkippedBecause(ExplainConsentBlock(gate.Reason));

        var now = _dateTime.UtcNow;
        var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);
        var limits = await SendLimits.CheckAsync(_context, customer.TenantId, customer.Id, template.Category, options, now, cancellationToken);
        if (!limits.Allowed)
            return SendRunResult.SkippedBecause($"{limits.Reason} Please try again later.");

        // Every resend is its own message with its own key, so it never collides with the original send.
        var idempotencyKey = $"{BuildIdempotencyKey(cc.Id, step.StepNumber)}:resend:{Guid.NewGuid():N}";
        if (_tenantContext.TenantId is { } tenantId &&
            !await _quota.TryConsumeWhatsAppTemplateAsync(tenantId, template.Category, QuotaKey(idempotencyKey, 1), idempotencyKey, cancellationToken))
            return SendRunResult.SkippedBecause("You have no message credits left. Add credits to your wallet (Billing) and try again.");

        var conversationId = await _conversations.GetOrCreateActiveConversationIdAsync(customer.Id, cancellationToken);
        var message = new Message
        {
            CustomerId = customer.Id,
            ConversationId = conversationId,
            CampaignCustomerId = cc.Id,
            CampaignStepNumber = step.StepNumber,
            Direction = MessageDirection.Outbound,
            MessageType = MessageType.Template,
            TemplateName = template.WhatsAppTemplateName,
            IdempotencyKey = idempotencyKey,
            Status = MessageStatus.Queued
        };
        _context.Messages.Add(message);
        await _context.SaveChangesAsync(cancellationToken);

        // The send path advances the customer (step, status, follow-up date); a resend must leave all of that alone.
        var (status, currentStep, lastSentAt, nextDue, stoppedReason) =
            (cc.Status, cc.CurrentStepNumber, cc.LastMessageSentAt, cc.NextFollowUpDueAt, cc.StoppedReason);

        var sent = await AttemptSendAsync(message, step, template, customer, cc, campaign, now, options, cancellationToken);

        cc.Status = status;
        cc.CurrentStepNumber = currentStep;
        cc.NextFollowUpDueAt = nextDue;
        cc.StoppedReason = stoppedReason;
        cc.LastMessageSentAt = sent ? now : lastSentAt;
        if (!sent)
        {
            // A manual resend is not retried behind the person's back.
            message.NextAttemptAt = null;
            message.AttemptCount = Math.Max(message.AttemptCount, options.MaxRetryAttempts);
        }
        await _context.SaveChangesAsync(cancellationToken);

        return new SendRunResult(1, sent ? 1 : 0, sent ? 0 : 1, 0)
        {
            Reasons = sent
                ? Array.Empty<string>()
                : new[] { $"WhatsApp did not accept the message ({message.FailureReason ?? "no reason given"}). Please try again after fixing this." },
        };
    }

    /// <summary>Closes Running campaigns that are done, so they stop showing as live: either every
    /// audience member has reached a final state (nobody Pending or awaiting a follow-up - a customer
    /// who never replies still finishes once the last step is sent), or the expected end date has
    /// passed. A campaign with no audience is never closed by the first rule.</summary>
    public async Task<CampaignCompletionResult> CompleteFinishedCampaignsAsync(Guid? campaignId = null, CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;
        var runningQuery = _context.Campaigns
            .Include(c => c.Steps)
            .Where(c => c.Status == CampaignStatus.Running);
        if (campaignId is { } scopeTo)
            runningQuery = runningQuery.Where(c => c.Id == scopeTo);
        var running = await runningQuery.ToListAsync(cancellationToken);
        var completed = new List<string>();
        var stillRunning = new List<string>();

        foreach (var campaign in running)
        {
            var members = _context.CampaignCustomers.Where(cc => cc.CampaignId == campaign.Id);
            var pastEnd = campaign.ExpectedEndAt() is { } end && now > end;
            var everyoneFinished = !pastEnd
                && await members.AnyAsync(cancellationToken)
                && !await members.AnyAsync(cc => cc.Status == CampaignCustomerStatus.Pending || cc.Status == CampaignCustomerStatus.WaitingForContent
                    || cc.Status == CampaignCustomerStatus.AwaitingResponse, cancellationToken);

            if (!pastEnd && !everyoneFinished)
            {
                stillRunning.Add(campaign.Name);
                continue;
            }

            campaign.Status = CampaignStatus.Completed;
            campaign.StoppedAt = now;
            completed.Add(campaign.Name);
        }

        if (completed.Count > 0)
            await _context.SaveChangesAsync(cancellationToken);

        return new CampaignCompletionResult(completed, stillRunning);
    }

    public async Task<SendRunResult> RetryFailedSendsAsync(Guid? campaignId = null, CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;
        var staleBefore = now - StaleQueuedThreshold;

        var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);

        var query = _context.Messages
            .Where(m =>
                (m.Status == MessageStatus.Failed && m.AttemptCount < options.MaxRetryAttempts && (m.NextAttemptAt == null || m.NextAttemptAt <= now)) ||
                (m.Status == MessageStatus.Queued && m.CreatedAt <= staleBefore));

        if (campaignId is { } id)
        {
            // Message has no CampaignId of its own, only CampaignCustomerId (see the class remarks
            // on why) - scoping to a campaign means going through CampaignCustomers instead of a
            // direct column comparison.
            var campaignCustomerIds = _context.CampaignCustomers.Where(cc => cc.CampaignId == id).Select(cc => cc.Id);
            query = query.Where(m => m.CampaignCustomerId != null && campaignCustomerIds.Contains(m.CampaignCustomerId.Value));
        }

        var messageIds = await query
            .OrderBy(m => m.CreatedAt)
            .Take(options.MaxSendsPerRun)
            .Select(m => m.Id)
            .ToListAsync(cancellationToken);

        var result = SendRunResult.Empty;
        foreach (var messageId in messageIds)
            result = Add(result, await RetryOneAsync(messageId, now, options, cancellationToken));

        return result;
    }

    public async Task<CampaignMessageRetryResultDto> RetryMessageAsync(Guid campaignId, Guid messageId, CancellationToken cancellationToken = default)
    {
        var message = await _context.Messages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken)
            ?? throw new NotFoundException(nameof(Message), messageId);

        var belongsToCampaign = message.CampaignCustomerId is { } campaignCustomerId &&
            await _context.CampaignCustomers.AnyAsync(cc => cc.Id == campaignCustomerId && cc.CampaignId == campaignId, cancellationToken);
        if (!belongsToCampaign)
            throw new NotFoundException(nameof(Message), messageId);

        if (message.Status != MessageStatus.Failed)
            throw new ConflictException($"Message is {message.Status}, not Failed - nothing to retry.");

        var now = _dateTime.UtcNow;
        var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);

        // RetryOneAsync re-loads the message by id, but it's the same tracked entity (same
        // DbContext, same identity map) as the `message` local above, so its mutations are
        // visible here without a reload.
        await RetryOneAsync(messageId, now, options, cancellationToken);

        return new CampaignMessageRetryResultDto(message.Status == MessageStatus.Sent, message.Status.ToString(), message.FailureReason);
    }

    public async Task<SendRunResult> ResendFailedForStepAsync(Guid campaignId, int stepNumber, CancellationToken cancellationToken = default)
    {
        var campaign = await _context.Campaigns.FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw new NotFoundException(nameof(Campaign), campaignId);
        if (campaign.Status != CampaignStatus.Running)
            throw new ConflictException($"Campaign is {campaign.Status}; failed messages can only be resent while it is Running.");

        var now = _dateTime.UtcNow;
        var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);

        var campaignCustomerIds = _context.CampaignCustomers.Where(cc => cc.CampaignId == campaignId).Select(cc => cc.Id);
        var messageIds = await _context.Messages
            .Where(m => m.Status == MessageStatus.Failed && m.CampaignStepNumber == stepNumber
                && m.CampaignCustomerId != null && campaignCustomerIds.Contains(m.CampaignCustomerId.Value))
            .OrderBy(m => m.CreatedAt)
            .Take(options.MaxSendsPerRun)
            .Select(m => m.Id)
            .ToListAsync(cancellationToken);

        var result = SendRunResult.Empty;
        foreach (var messageId in messageIds)
            result = Add(result, await RetryOneAsync(messageId, now, options, cancellationToken));

        return result;
    }

    /// <summary>Loads one campaign customer fresh and attempts the lowest active step at or after
    /// <paramref name="fromStepNumber"/> - used for both initial sends (fromStepNumber 0) and
    /// follow-ups (fromStepNumber = CurrentStepNumber + 1).</summary>
    private async Task<SendRunResult> ProcessOneAsync(Guid campaignCustomerId, int fromStepNumber, DateTime now, MessagingOptions options, CancellationToken cancellationToken)
    {
        var cc = await _context.CampaignCustomers.FirstOrDefaultAsync(x => x.Id == campaignCustomerId, cancellationToken);
        if (cc is null)
            return SendRunResult.SkippedBecause("This customer is no longer part of the campaign.");

        var campaign = await _context.Campaigns
            .Include(c => c.Steps).ThenInclude(s => s.StepMedia)
            .FirstOrDefaultAsync(c => c.Id == cc.CampaignId, cancellationToken);

        // ProcessInitialSendsAsync/ProcessFollowUpsAsync already select candidates only from Running
        // campaigns, but that selection and this method's own campaign load are two separate queries -
        // a Stop call landing in between them would otherwise still be able to slip a send through.
        // Re-checking here, not just at selection time, closes that window. Left untouched rather than
        // force-completed: StopAsync already decided what happens to this customer's status.
        if (campaign is not null && campaign.Status != CampaignStatus.Running)
            return SendRunResult.SkippedBecause("The campaign is not running right now. Start or resume it first.");

        // The lowest active step at or after fromStepNumber, not exactly fromStepNumber - a step can
        // be deactivated (CampaignStep.IsActive) without being removed, and CampaignService no longer
        // allows removing/adding steps out of sequence, but it still allows deactivating one in place.
        // Requiring an exact match here would treat that gap as "nothing left to send" and silently
        // drop every follow-up after it instead of skipping over the disabled one.
        var step = campaign?.Steps
            .Where(s => s.StepNumber >= fromStepNumber && s.IsActive)
            .OrderBy(s => s.StepNumber)
            .FirstOrDefault();

        if (campaign is null || step is null)
        {
            // No further active step: nothing more will ever be sent to this customer in this
            // campaign, so there is no point leaving them "awaiting" one.
            if (cc.Status == CampaignCustomerStatus.AwaitingResponse)
            {
                cc.Status = CampaignCustomerStatus.Completed;
                cc.NextFollowUpDueAt = null;
                await _context.SaveChangesAsync(cancellationToken);
            }

            return SendRunResult.SkippedBecause("There is no next message left for this customer (the remaining steps are switched off or already sent), so they are marked Completed.");
        }

        // IgnoreQueryFilters not needed: a soft-deleted customer simply will not be found, and
        // "not found" is handled the same as "opted out" below.
        var customer = await _context.Customers.FirstOrDefaultAsync(c => c.Id == cc.CustomerId, cancellationToken);
        if (customer is null || customer.OptInStatus == OptInStatus.OptedOut)
        {
            cc.Status = CampaignCustomerStatus.OptedOut;
            cc.StoppedReason = "Customer is not opted in";
            cc.NextFollowUpDueAt = null;
            await _context.SaveChangesAsync(cancellationToken);
            return SendRunResult.SkippedBecause("This customer has said they don't want messages (opted out), so nothing more will be sent to them.");
        }

        // A customer who has never decided (PendingOptIn) is left exactly where cc already is -
        // Pending/AwaitingResponse - rather than terminally OptedOut: they may still opt in, at which
        // point this same step becomes sendable on a later tick. Previously unreachable, since
        // CampaignService.SetAudienceAsync only ever attached OptedIn customers; reachable when a customer
        // mapped to a campaign by lead discovery is later set back to PendingOptIn by hand.
        if (customer.OptInStatus is OptInStatus.PendingOptIn or OptInStatus.WaitingForConsent)
        {
            await ReportAsync(cc, step.StepNumber, SendIssueCodes.ConsentMissing, "The customer has not given permission (consent) yet.",
                "Nothing to do if the consent invitation is out; otherwise record the customer's consent.", null, cancellationToken);
            return SendRunResult.SkippedBecause("This customer has not given permission (consent) yet. The message goes out by itself once they agree.");
        }

        var idempotencyKey = BuildIdempotencyKey(cc.Id, step.StepNumber);
        var existing = await _context.Messages.AsNoTracking()
            .Where(m => m.IdempotencyKey == idempotencyKey)
            .Select(m => new { m.Status, m.AttemptCount, m.NextAttemptAt, m.CreatedAt, m.FailureReason })
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            // An earlier run already reserved this key - the retry job (or a manual Retry) owns it from here, not this one.
            // Say what actually happened to it: "on its way" is only true while it is still being sent.
            var retryJobEnabled = !await _context.TenantJobSchedules.AnyAsync(
                x => x.TenantId == cc.TenantId && x.JobType == TenantJobTypes.CampaignSendRetries && !x.IsEnabled, cancellationToken);
            var diagnosis = ExistingMessageDiagnosis.Diagnose(existing.Status, existing.AttemptCount, existing.NextAttemptAt, existing.CreatedAt,
                existing.FailureReason, options.MaxRetryAttempts, retryJobEnabled, now);
            if (diagnosis.Code is not null)
                await ReportAsync(cc, step.StepNumber, diagnosis.Code, diagnosis.Reason, diagnosis.Fix, existing.FailureReason, cancellationToken);
            return SendRunResult.SkippedBecause(diagnosis.ForTenant);
        }

        var template = step.MessageTemplateId.HasValue
            ? await _context.MessageTemplates.FirstOrDefaultAsync(t => t.Id == step.MessageTemplateId, cancellationToken)
            : null;
        if (template is null || !_templatePolicy.CanSend(template))
        {
            _logger.LogWarning(
                "Skipping step {StepNumber} for campaign customer {CampaignCustomerId}: template is missing or not Approved",
                step.StepNumber, cc.Id);

            // The first message of a customer whose consent is on record has no content to send: the audience row shows WaitingForContent,
            // and the scheduled send resumes it once a template is approved. Past the first step, the row is left where it is.
            if (cc.Status == CampaignCustomerStatus.Pending && cc.CurrentStepNumber < 0)
            {
                cc.Status = CampaignCustomerStatus.WaitingForContent;
                cc.StoppedReason = template is null
                    ? $"Step {step.StepNumber} has no template yet."
                    : !template.IsActive ? $"The template '{template.Name}' is inactive." : $"The template '{template.Name}' is not approved by WhatsApp yet.";
                AddHistory(cc, customer, CustomerHistoryEventTypes.WaitingForContent, CampaignCustomerStatus.Pending.ToString(), cc.Status.ToString(), cc.StoppedReason, now);
                await _context.SaveChangesAsync(cancellationToken);
            }

            var templateProblem = template is null
                ? "The next message of this campaign has no WhatsApp template yet."
                : !template.IsActive
                    ? $"The WhatsApp template '{template.Name}' is switched off."
                    : $"The WhatsApp template '{template.Name}' is not approved by WhatsApp yet.";
            var fix = template is not null && !template.IsActive
                ? "Switch the template back on (Templates), or pick another approved template for this step (Edit step)."
                : "Pick an approved template for this step (Edit step), or wait for approval - it is sent by itself after that.";
            await ReportAsync(cc, step.StepNumber, SendIssueCodes.TemplateNotReady, templateProblem, fix, null, cancellationToken);
            return SendRunResult.SkippedBecause($"{templateProblem} {fix}");
        }

        // The central consent gate: complete consent record, and a scope that covers this template's category.
        // Leaves cc where it is, as for PendingOptIn above - recording the missing proof or widening the scope
        // lets this step send on a later tick.
        var gate = TemplateSendGate.Evaluate(customer, template.Category);
        if (!gate.Allowed)
        {
            _logger.LogInformation(
                "Not sending step {StepNumber} to campaign customer {CampaignCustomerId}: {Reason}",
                step.StepNumber, cc.Id, gate.Reason);
            await ReportAsync(cc, step.StepNumber, SendIssueCodes.ConsentMissing, ExplainConsentBlock(gate.Reason),
                "Update the customer's consent, or use a template their consent covers.", gate.Reason, cancellationToken);
            return SendRunResult.SkippedBecause(ExplainConsentBlock(gate.Reason));
        }

        // Volume rules (daily cap, promotions per contact). Only on a fresh send: a retry already holds its
        // reserved row, which these counts would include, so it was checked when it was reserved.
        var limits = await SendLimits.CheckAsync(_context, customer.TenantId, customer.Id, template.Category, options, now, cancellationToken);
        if (!limits.Allowed)
        {
            _logger.LogInformation(
                "Holding step {StepNumber} for campaign customer {CampaignCustomerId}: {Reason}",
                step.StepNumber, cc.Id, limits.Reason);
            await ReportAsync(cc, step.StepNumber, SendIssueCodes.SendLimit, limits.Reason ?? "A sending limit is holding the message.",
                "It goes out by itself once the limit allows.", null, cancellationToken);
            return SendRunResult.SkippedBecause($"{limits.Reason} The message waits and goes out by itself once the limit allows.");
        }

        // Prepaid quota is spent BEFORE the API is called, so a tenant can never send what it hasn't paid for.
        // Out of quota reads as "nothing left to send this tick" - the customer stays Pending and the campaign
        // resumes by itself once the tenant buys credits or its plan renews. Keyed per attempt (see QuotaKey).
        if (_tenantContext.TenantId is { } tenantId &&
            !await _quota.TryConsumeWhatsAppTemplateAsync(tenantId, template.Category, QuotaKey(idempotencyKey, 1), idempotencyKey, cancellationToken))
        {
            await ReportNoCreditsAsync(cc, step.StepNumber, cancellationToken);
            return SendRunResult.SkippedBecause(
                "You have no message credits left. Add credits to your wallet (Billing) and the message goes out by itself.");
        }

        // Every message belongs to a conversation thread (Phase 4's Messages/Conversations
        // unification), campaign-originated ones included - a customer's transcript is one thread
        // regardless of whether a message came from a campaign or an inbound reply.
        var conversationId = await _conversations.GetOrCreateActiveConversationIdAsync(customer.Id, cancellationToken);

        var message = new Message
        {
            CustomerId = customer.Id,
            ConversationId = conversationId,
            CampaignCustomerId = cc.Id,
            CampaignStepNumber = step.StepNumber,
            Direction = MessageDirection.Outbound,
            MessageType = MessageType.Template,
            TemplateName = template.WhatsAppTemplateName,
            IdempotencyKey = idempotencyKey,
            Status = MessageStatus.Queued
        };
        _context.Messages.Add(message);
        // Reserve the idempotency key BEFORE calling the external API - see class remarks.
        await _context.SaveChangesAsync(cancellationToken);

        var wasWaiting = cc.Status == CampaignCustomerStatus.WaitingForContent;
        var isFirstMessage = cc.CurrentStepNumber < 0;
        var statusBefore = cc.Status.ToString();

        var sent = await AttemptSendAsync(message, step, template, customer, cc, campaign, now, options, cancellationToken);

        if (isFirstMessage)
        {
            if (sent)
            {
                cc.StoppedReason = null;   // no longer waiting for anything
                if (wasWaiting)
                    AddHistory(cc, customer, CustomerHistoryEventTypes.ContentAvailable, statusBefore, cc.Status.ToString(),
                        "The content is ready; the first message goes out now, once.", now);
                AddHistory(cc, customer, CustomerHistoryEventTypes.FirstMessageSent, statusBefore, cc.Status.ToString(),
                    $"Step {step.StepNumber} sent using template '{template.Name}'.", now, message.WhatsAppMessageId);
            }
            else
            {
                AddHistory(cc, customer, CustomerHistoryEventTypes.FirstMessageFailed, statusBefore, cc.Status.ToString(),
                    message.FailureReason ?? "WhatsApp rejected the send.", now, message.WhatsAppMessageId);
            }

            await _context.SaveChangesAsync(cancellationToken);
        }

        return new SendRunResult(1, sent ? 1 : 0, sent ? 0 : 1, 0)
        {
            Reasons = sent
                ? Array.Empty<string>()
                : new[]
                {
                    message.NextAttemptAt is not null
                        ? $"WhatsApp did not accept the message ({message.FailureReason ?? "no reason given"}). It is tried again by itself."
                        : $"The message could not be confirmed as sent ({message.FailureReason ?? "no reason given"}). It is not retried by itself - check the customer's chat before sending again.",
                },
        };
    }

    /// <summary>Turns the consent gate's reason into what the tenant should do about it, in plain words.</summary>
    private static string ExplainConsentBlock(string? gateReason) => gateReason switch
    {
        { } r when r.Contains("promotional", StringComparison.OrdinalIgnoreCase) =>
            "This customer agreed to service messages only, but this step uses a promotional (Marketing) template. " +
            "Open the customer and use \"Update consent\" to include promotional messages, or use a Utility template for this step.",
        { } r when r.Contains("incomplete", StringComparison.OrdinalIgnoreCase) =>
            "This customer's permission (consent) record is missing some details (when, how, proof). Open the customer and complete their consent.",
        { } r when r.Contains("opted out", StringComparison.OrdinalIgnoreCase) =>
            "This customer has said they don't want messages (opted out), so nothing will be sent to them.",
        _ => "This customer has not given permission (consent) to receive messages yet. Open the customer and record their consent.",
    };

    private async Task<SendRunResult> RetryOneAsync(Guid messageId, DateTime now, MessagingOptions options, CancellationToken cancellationToken)
    {
        var message = await _context.Messages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
        if (message is null || message.CampaignCustomerId is null || message.CampaignStepNumber is null)
            return SendRunResult.Empty with { Considered = 1, Skipped = 1 };

        var cc = await _context.CampaignCustomers.FirstOrDefaultAsync(x => x.Id == message.CampaignCustomerId, cancellationToken);
        var campaign = cc is null
            ? null
            : await _context.Campaigns.Include(c => c.Steps).ThenInclude(s => s.StepMedia).FirstOrDefaultAsync(c => c.Id == cc.CampaignId, cancellationToken);
        var step = campaign?.Steps.FirstOrDefault(s => s.StepNumber == message.CampaignStepNumber);
        var customer = cc is null ? null : await _context.Customers.FirstOrDefaultAsync(c => c.Id == cc.CustomerId, cancellationToken);

        if (cc is null || campaign is null || step is null || customer is null)
        {
            // Something the message pointed at no longer exists - stop retrying rather than looping forever.
            message.Status = MessageStatus.Failed;
            message.FailureReason = "Referenced campaign, step or customer no longer exists.";
            message.NextAttemptAt = null;
            await _context.SaveChangesAsync(cancellationToken);
            return SendRunResult.Empty with { Considered = 1, Skipped = 1 };
        }

        // A message can be queued for retry while its campaign is Running and then have that
        // campaign Paused, Stopped or Completed before the retry actually runs - StopAsync only
        // force-completes CampaignCustomers that were AwaitingResponse, it does not touch Messages
        // still waiting on a retry, so without this check a stopped campaign could still have WhatsApp
        // called on its behalf. See the equivalent check in ProcessOneAsync for fresh sends.
        if (campaign.Status != CampaignStatus.Running)
        {
            message.Status = MessageStatus.Failed;
            message.FailureReason = $"Campaign is {campaign.Status}, not Running - retry abandoned.";
            message.NextAttemptAt = null;
            message.AttemptCount = Math.Max(message.AttemptCount, options.MaxRetryAttempts);
            await _context.SaveChangesAsync(cancellationToken);
            await ReportAbandonedAsync(cc, message, cancellationToken);
            return SendRunResult.Empty with { Considered = 1, Skipped = 1 };
        }

        if (customer.OptInStatus != OptInStatus.OptedIn)
        {
            message.Status = MessageStatus.Failed;
            message.FailureReason = "Customer opted out before retry";
            message.NextAttemptAt = null;
            message.AttemptCount = Math.Max(message.AttemptCount, options.MaxRetryAttempts);

            if (cc.Status is CampaignCustomerStatus.Pending or CampaignCustomerStatus.WaitingForContent or CampaignCustomerStatus.AwaitingResponse)
            {
                cc.Status = CampaignCustomerStatus.OptedOut;
                cc.StoppedReason = "Customer is not opted in";
                cc.NextFollowUpDueAt = null;
            }

            await _context.SaveChangesAsync(cancellationToken);
            return SendRunResult.Empty with { Considered = 1, Skipped = 1 };
        }

        var template = step.MessageTemplateId.HasValue
            ? await _context.MessageTemplates.FirstOrDefaultAsync(t => t.Id == step.MessageTemplateId, cancellationToken)
            : null;
        if (template is null)
        {
            message.Status = MessageStatus.Failed;
            message.FailureReason = "Step no longer has a template assigned.";
            message.NextAttemptAt = null;
            await _context.SaveChangesAsync(cancellationToken);
            await ReportAbandonedAsync(cc, message, cancellationToken);
            return SendRunResult.Empty with { Considered = 1, Skipped = 1 };
        }

        // The provider may have changed since the first attempt (e.g. QR bridge -> Meta), so the template must still be sendable now.
        if (!_templatePolicy.CanSend(template))
        {
            message.Status = MessageStatus.Failed;
            message.FailureReason = "Template is not sendable (inactive, or not Approved for the current provider) - retry abandoned.";
            message.NextAttemptAt = null;
            message.AttemptCount = Math.Max(message.AttemptCount, options.MaxRetryAttempts);
            await _context.SaveChangesAsync(cancellationToken);
            await ReportAbandonedAsync(cc, message, cancellationToken);
            return SendRunResult.Empty with { Considered = 1, Skipped = 1 };
        }

        var retryGate = TemplateSendGate.Evaluate(customer, template.Category);
        if (!retryGate.Allowed)
        {
            message.Status = MessageStatus.Failed;
            message.FailureReason = $"Consent check failed before retry: {retryGate.Reason}";
            message.NextAttemptAt = null;
            message.AttemptCount = Math.Max(message.AttemptCount, options.MaxRetryAttempts);
            await _context.SaveChangesAsync(cancellationToken);
            await ReportAbandonedAsync(cc, message, cancellationToken);
            return SendRunResult.Empty with { Considered = 1, Skipped = 1 };
        }

        // A retry is a new attempt and so a new spend. A message stuck at Queued whose first attempt already
        // spent (the process died mid-send) hits the same key and is not charged twice.
        if (!await _quota.TryConsumeWhatsAppTemplateAsync(message.TenantId, template.Category, QuotaKey(message.IdempotencyKey, message.AttemptCount + 1), message.IdempotencyKey, cancellationToken))
        {
            await ReportNoCreditsAsync(cc, message.CampaignStepNumber.Value, cancellationToken);
            return SendRunResult.Empty with { Considered = 1, Skipped = 1 };
        }

        var sent = await AttemptSendAsync(message, step, template, customer, cc, campaign, now, options, cancellationToken);
        return new SendRunResult(1, sent ? 1 : 0, sent ? 0 : 1, 0);
    }

    /// <summary>One quota spend per send attempt: the attempt number is part of the key, so a failed attempt can
    /// be given back without it colliding with the next attempt's spend.</summary>
    private static string QuotaKey(string idempotencyKey, int attempt) => $"wa:{idempotencyKey}:{attempt}";

    /// <summary>Calls WhatsApp and records the outcome on both the message and, on success, the
    /// campaign customer's progress. Shared by a fresh send and a retry of an existing message.</summary>
    private async Task<bool> AttemptSendAsync(
        Message message,
        CampaignStep step,
        MessageTemplate template,
        Customer customer,
        CampaignCustomer cc,
        Campaign campaign,
        DateTime now,
        MessagingOptions options,
        CancellationToken cancellationToken)
    {
        // The variables come from the approved template's own body - the text Meta holds and the customer sees -
        // so they cannot disagree with it (a mismatch is Meta's "(#132000) Number of parameters does not match").
        // The step's own text is only a fallback for a template with no body.
        var body = string.IsNullOrWhiteSpace(template.BodyText) ? step.MessageText : template.BodyText;
        var (resolvedText, parameterValues) = TemplatePlaceholderResolver.Resolve(body, customer);

        // The image comes from the template (Meta requires it on every send of a template created with one), not from
        // the step: a header parameter for a template without an image header is rejected.
        var mediaUrl = await TemplateHeaderImage.ResolveUrlAsync(_context, template, cancellationToken, _mediaStorage);

        var result = await _whatsApp.SendTemplateMessageAsync(
            customer.PhoneNumberE164, template.WhatsAppTemplateName, template.Language, parameterValues, mediaUrl, cancellationToken);

        message.Text = resolvedText;
        message.AttemptCount++;

        if (_providerAlerts is not null)
        {
            if (!result.Success && WhatsAppSalesAutomation.Application.Platform.ProviderBillingErrors.IsMetaPaymentBlocked(result.ErrorMessage))
                await _providerAlerts.ReportAsync(
                    WhatsAppSalesAutomation.Application.Platform.ProviderNames.MetaWhatsApp,
                    WhatsAppSalesAutomation.Application.Platform.ProviderAlertKinds.PaymentBlocked, message.TenantId, result.ErrorMessage, cancellationToken);
        }

        if (result.Success)
        {
            message.Status = MessageStatus.Sent;
            message.WhatsAppMessageId = result.WhatsAppMessageId;
            message.Provider = result.Provider;
            message.SentAt = now;
            message.FailureReason = null;
            message.NextAttemptAt = null;

            if (message.ConversationId is { } conversationId)
            {
                var conversation = await _context.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId, cancellationToken);
                if (conversation is not null)
                    conversation.LastMessageAt = now;
            }

            cc.CurrentStepNumber = step.StepNumber;
            cc.LastMessageSentAt = now;

            // Same gap-tolerance as the lookup in ProcessOneAsync, and for the same reason: the
            // immediate next-numbered step may have been deactivated without being removed, and an
            // exact match here would mark the customer Completed with active later steps still unsent.
            var nextStep = campaign.Steps
                .Where(s => s.StepNumber > step.StepNumber && s.IsActive)
                .OrderBy(s => s.StepNumber)
                .FirstOrDefault();
            if (nextStep is not null)
            {
                cc.Status = CampaignCustomerStatus.AwaitingResponse;
                cc.NextFollowUpDueAt = now.AddDays(nextStep.DelayDaysAfterPrevious);
            }
            else
            {
                cc.Status = CampaignCustomerStatus.Completed;
                cc.NextFollowUpDueAt = null;
            }
        }
        else if (result.Ambiguous)
        {
            // The request may already have been accepted (a timeout, an unreadable reply), so it must NOT be retried: that could message the customer twice.
            // It is parked for a person to check, the quota spend is kept (it may well have been sent), and the customer is not advanced.
            message.Status = MessageStatus.Failed;
            message.FailureReason = $"Outcome unknown - not retried automatically so the customer is not messaged twice. {result.ErrorMessage}";
            message.NextAttemptAt = null;
            message.AttemptCount = Math.Max(message.AttemptCount, options.MaxRetryAttempts);
            cc.Status = CampaignCustomerStatus.Failed;
            cc.StoppedReason = $"Step {step.StepNumber}: the send outcome is unknown and needs checking before it is sent again.";
            cc.NextFollowUpDueAt = null;
        }
        else
        {
            message.Status = MessageStatus.Failed;
            message.FailureReason = result.ErrorMessage;

            // Nothing was delivered, so nothing is charged; a retry spends afresh.
            await _quota.ReleaseAsync(message.TenantId, QuotaKey(message.IdempotencyKey, message.AttemptCount), cancellationToken);

            if (message.AttemptCount >= options.MaxRetryAttempts)
            {
                message.NextAttemptAt = null;
                cc.Status = CampaignCustomerStatus.Failed;
                cc.StoppedReason = $"Step {step.StepNumber} failed after {message.AttemptCount} attempt(s): {result.ErrorMessage}";
                cc.NextFollowUpDueAt = null;
            }
            else
            {
                var backoff = options.RetryBackoffMinutes;
                var minutes = backoff.Length == 0 ? 5 : backoff[Math.Min(message.AttemptCount - 1, backoff.Length - 1)];
                message.NextAttemptAt = now.AddMinutes(minutes);
            }
        }

        await _context.SaveChangesAsync(cancellationToken);

        if (result.Success)
        {
            if (_issues is not null)
                await _issues.ResolveAsync(SendIssueReport.CustomerKey(cc.Id, step.StepNumber), cancellationToken);
        }
        else
        {
            var (code, fix) = result.Ambiguous
                ? (SendIssueCodes.OutcomeUnknown, "Check the customer's chat before sending again; it is not retried by itself.")
                : message.NextAttemptAt is null
                    ? (SendIssueCodes.GivenUp, "Fix the cause, then use Retry on the message in the customer's history.")
                    : (SendIssueCodes.SendFailed, "It is retried automatically. If the same error repeats, fix the cause (for example the WhatsApp connection).");
            await ReportAsync(cc, step.StepNumber, code, $"The message was not sent: {result.ErrorMessage ?? "no reason given"}", fix,
                result.ErrorMessage, cancellationToken);
        }

        return result.Success;
    }

    private Task ReportAsync(CampaignCustomer cc, int stepNumber, string code, string reason, string fix, string? detail, CancellationToken cancellationToken) =>
        _issues is null
            ? Task.CompletedTask
            : _issues.ReportAsync(new SendIssueReport(
                SendIssueReport.CustomerKey(cc.Id, stepNumber), cc.TenantId, code, reason, fix, detail, cc.CampaignId, cc.Id, cc.CustomerId, stepNumber),
                cancellationToken);

    private Task ReportAbandonedAsync(CampaignCustomer cc, Message message, CancellationToken cancellationToken) =>
        ReportAsync(cc, message.CampaignStepNumber!.Value, SendIssueCodes.GivenUp, $"The retry was given up: {message.FailureReason}",
            "Fix the cause, then use Retry on the message in the customer's history.", message.FailureReason, cancellationToken);

    private Task ReportNoCreditsAsync(CampaignCustomer cc, int stepNumber, CancellationToken cancellationToken) =>
        ReportAsync(cc, stepNumber, SendIssueCodes.NoCredits, "The tenant has no message credits left.",
            "Add credits to the tenant's wallet; the message then goes out by itself.", null, cancellationToken);

    /// <summary>One entry on the customer's history for something that happened to them in this campaign.</summary>
    private void AddHistory(
        CampaignCustomer cc, Customer customer, string eventType, string? previousStatus, string? newStatus, string? reason, DateTime at,
        string? providerReference = null)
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
            CampaignId = cc.CampaignId,
            CorrelationId = cc.Id.ToString("N"),
            ProviderReference = providerReference
        });
    }

    private static string BuildIdempotencyKey(Guid campaignCustomerId, int stepNumber) => $"{campaignCustomerId}:step{stepNumber}";

    private static SendRunResult Add(SendRunResult total, SendRunResult next) => new(
        total.Considered + next.Considered,
        total.Sent + next.Sent,
        total.Failed + next.Failed,
        total.Skipped + next.Skipped)
    {
        Reasons = next.Reasons.Count == 0 ? total.Reasons : total.Reasons.Concat(next.Reasons).ToList(),
    };
}
