using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Options;
using WhatsAppSalesAutomation.Application.Handoffs;
using WhatsAppSalesAutomation.Application.KnowledgeBase;
using WhatsAppSalesAutomation.Application.Leads;
using WhatsAppSalesAutomation.Application.Leads.FollowUps;
using WhatsAppSalesAutomation.Application.Bookings;
using WhatsAppSalesAutomation.Domain.Constants;
using WhatsAppSalesAutomation.Domain.Entities.Ai;
using WhatsAppSalesAutomation.Domain.Entities.Conversations;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Ai;

/// <summary>
/// Implements architecture doc &sect;8's state machine. Called once per non-opt-out inbound message,
/// after InboundWebhookProcessor has already persisted the Message and opened/reused the Conversation.
///
/// How the three modes differ. Human: the AI never runs. AI: the AI replies on its own and raises a
/// handoff when it should not. Hybrid: the same decisions, but wherever AI mode would escalate - and
/// for as long as a handoff is open - the AI's reply is held as a DRAFT for the agent instead of being
/// sent, so the customer is never left waiting in silence and the model never speaks for the business
/// on money or complaints. Everything else in Hybrid (a plain product question) is answered directly.
///
/// One deliberate simplification remains: Mode == AI never sends an "optional holding message" on
/// escalation - the doc marks it optional and it adds a second outbound send to reason about.
/// </summary>
public class ConversationOrchestrator : IConversationOrchestrator
{
    private readonly IApplicationDbContext _context;
    private readonly IDateTimeProvider _dateTime;
    private readonly IAiService _ai;
    private readonly IKnowledgeBaseService _knowledgeBase;
    private readonly ILeadService _leads;
    private readonly IHandoffService _handoffs;
    private readonly IHandoffSummaryBuilder _handoffSummary;
    private readonly IWhatsAppService _whatsApp;
    private readonly INotificationService _notifications;
    private readonly ITenantConfigOverrideProvider _tenantConfig;
    private readonly IAiUsageService _aiUsage;
    private readonly IQualificationPlanner _qualification;
    private readonly ILeadScoringService _scoring;
    private readonly IAiReplyValidator _validator;
    private readonly ICrmContextBuilder _crm;
    private readonly ILeadFollowUpService _followUps;
    private readonly ILogger<ConversationOrchestrator> _logger;
    private readonly WhatsAppSalesAutomation.Application.ProductKnowledge.IProductKnowledgeServing? _productKnowledge;
    private readonly IBookingRecorder? _bookings;

    private readonly WhatsAppSalesAutomation.Application.Platform.IProviderAlertService? _providerAlerts;

    public ConversationOrchestrator(
        IApplicationDbContext context,
        IDateTimeProvider dateTime,
        IAiService ai,
        IKnowledgeBaseService knowledgeBase,
        ILeadService leads,
        IHandoffService handoffs,
        IHandoffSummaryBuilder handoffSummary,
        IWhatsAppService whatsApp,
        INotificationService notifications,
        ITenantConfigOverrideProvider tenantConfig,
        IAiUsageService aiUsage,
        IQualificationPlanner qualification,
        ILeadScoringService scoring,
        IAiReplyValidator validator,
        ICrmContextBuilder crm,
        ILeadFollowUpService followUps,
        ILogger<ConversationOrchestrator> logger,
        WhatsAppSalesAutomation.Application.ProductKnowledge.IProductKnowledgeServing? productKnowledge = null,
        IBookingRecorder? bookings = null,
        WhatsAppSalesAutomation.Application.Platform.IProviderAlertService? providerAlerts = null)
    {
        _providerAlerts = providerAlerts;
        _bookings = bookings;
        _productKnowledge = productKnowledge;
        _aiUsage = aiUsage;
        _context = context;
        _dateTime = dateTime;
        _ai = ai;
        _knowledgeBase = knowledgeBase;
        _leads = leads;
        _handoffs = handoffs;
        _handoffSummary = handoffSummary;
        _whatsApp = whatsApp;
        _notifications = notifications;
        _tenantConfig = tenantConfig;
        _qualification = qualification;
        _scoring = scoring;
        _validator = validator;
        _crm = crm;
        _followUps = followUps;
        _logger = logger;
    }

    public async Task HandleInboundMessageAsync(Guid conversationId, Guid customerId, Guid inboundMessageId, CancellationToken cancellationToken = default)
    {
        var conversation = await _context.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId, cancellationToken);
        var customer = await _context.Customers.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken);
        var inboundMessage = await _context.Messages.FirstOrDefaultAsync(m => m.Id == inboundMessageId, cancellationToken);

        // Defensive only - InboundWebhookProcessor just created all three rows in the same unit of
        // work immediately before calling this, so a miss here would mean something else deleted them
        // in between, not a normal code path.
        if (conversation is null || customer is null || inboundMessage is null)
        {
            _logger.LogWarning(
                "ConversationOrchestrator could not load Conversation/Customer/Message for {ConversationId}/{CustomerId}/{MessageId} - skipping.",
                conversationId, customerId, inboundMessageId);
            return;
        }

        // "no AI action, notify assigned agent via SignalR" (architecture doc §8) - the agent
        // notification itself already happened via InboundWebhookProcessor's unconditional
        // NotifyNewInboundMessageAsync call, so there is nothing left to do here. No AiInteraction row
        // is written for a Human-mode turn - see that entity's own doc comment for why.
        if (conversation.Mode == ConversationMode.Human)
            return;

        // The tenant's switch (set by the platform administrator). ON: facts come only from the published product knowledge, and "nothing approved found" is a
        // state the agent must handle without inventing - see the validator and the escalation below. OFF (default): as it always was.
        var serving = _productKnowledge is not null && await _productKnowledge.IsEnabledAsync(cancellationToken);

        var retrieved = await _knowledgeBase.RetrieveRelevantChunksAsync(inboundMessage.Text ?? string.Empty, cancellationToken);
        var groundingChunks = retrieved
            .Select(r => new AiKnowledgeSnippet(r.ChunkId, r.Text, r.RelevanceScore, r.KnowledgeItemId, r.KnowledgeVersionId, r.IsMaterialClaim))
            .ToList();

        // Resolved per call (not once per DI scope) - merges this tenant's Ai:* overrides, if any,
        // over the platform default. See ITenantConfigOverrideProvider's own doc comment. The ambient
        // tenant is already set correctly by the time this runs - see InboundWebhookProcessor's own
        // doc comment.
        var options = await _tenantConfig.GetAiOptionsAsync(cancellationToken);

        var historyRows = await _context.Messages
            .Where(m => m.ConversationId == conversationId && m.Id != inboundMessageId)
            .OrderByDescending(m => m.CreatedAt)
            .Take(options.ConversationHistoryTurns)
            .ToListAsync(cancellationToken);
        historyRows.Reverse(); // oldest first, for a natural reading order in the prompt

        // The lead is resolved before the AI call now, not after: the qualification plan cannot be
        // built without it, and the plan is what the prompt is shaped around. A side effect is that a
        // lead now exists even when the AI never runs (no quota, provider down) - which is the more
        // honest record anyway: someone who messaged us is a lead whether or not our model was up.
        var leadId = await _leads.GetOrCreateActiveLeadIdAsync(customerId, campaignId: null, cancellationToken);
        var lead = await _context.Leads.FirstOrDefaultAsync(l => l.Id == leadId, cancellationToken);

        var business = await BuildBusinessProfileAsync(conversation.TenantId, cancellationToken);

        // Hot leads stop being asked questions. Enforced by withholding the questions from the prompt
        // rather than by instructing the model not to use them.
        var qualificationPaused = lead?.HotLeadDetectedAt is not null;
        var plan = await _qualification.PlanAsync(leadId, qualificationPaused, cancellationToken);

        // What the CRM already holds, gathered before the model is asked anything so it can use it rather
        // than make the customer repeat it.
        var crm = await _crm.BuildAsync(
            customerId, leadId, conversationId,
            plan.Known.Select(k => k.FieldKey).ToHashSet(StringComparer.OrdinalIgnoreCase),
            options.MinFieldExtractionConfidence,
            cancellationToken);

        var context = new AiConversationContext(
            conversationId,
            customer.FullName,
            inboundMessage.Text ?? string.Empty,
            historyRows.Select(m => new AiConversationTurn(m.Direction, m.Text ?? string.Empty, m.CreatedAt)).ToList(),
            groundingChunks,
            conversation.Summary,
            business,
            plan.SchemaFields,
            plan.Known,
            plan.ToAsk,
            qualificationPaused,
            customer.PreferredLanguage,
            crm,
            serving);

        // Metered: subscription state and credit are checked, and one AI conversation is spent, before the model is
        // called (the provider bills whether or not the AI ends up replying or escalating). Refused - no credit, trial
        // used up, subscription expired or cancelled - the customer is handed to a human instead of being left
        // unanswered, and the team is told why. A retry of this same inbound message never spends twice.
        var authorization = await _aiUsage.AuthorizeAsync(conversation.TenantId, "ConversationReply", inboundMessageId.ToString(), cancellationToken);
        if (!authorization.Allowed)
        {
            conversation.Status = ConversationStatus.Escalated;
            var blockedHandoff = await _handoffs.GetOrCreateOpenHandoffAsync(
                conversationId,
                nameof(HandoffTriggerReason.RuleTriggered),
                authorization.Message ?? AiUsageService.InsufficientCreditsMessage,
                cancellationToken: cancellationToken);
            await _notifications.NotifyNewHandoffAsync(blockedHandoff.Id, conversationId, blockedHandoff.TriggerReason, cancellationToken);
            await _context.SaveChangesAsync(cancellationToken);
            return;
        }

        var transactionId = authorization.TransactionId!.Value;

        // A call that throws is a platform failure like any other: the credit goes back before the error moves on.
        async Task<AiReplyResult> CallAiAsync(AiConversationContext aiContext)
        {
            try
            {
                return await _ai.GetResponseAsync(aiContext, cancellationToken);
            }
            catch (Exception ex)
            {
                await _aiUsage.FailAsync(transactionId, ex.Message, null, null, CancellationToken.None);
                throw;
            }
        }

        var result = await CallAiAsync(context);

        // Nothing the model returned is trusted yet. Everything below works from the validated view.
        var validated = _validator.Validate(result, context);

        // "Do not ask what they just told you" is a rule for the model, and a model can slip. The check
        // here is what makes it a guarantee: a reply that asks for something this very message answered
        // (or that was already on file) is thrown away and the model is asked again, now knowing it.
        if (AskedWhatWasAlreadyAnswered(result, validated, plan, options, qualificationPaused) is { } answered)
        {
            _logger.LogInformation(
                "AI reply on conversation {ConversationId} asked for '{FieldKey}', which is already answered - asking the model again with it filled in.",
                conversationId, result.AskedFieldKey);

            context = context with { KnownFields = answered.Known, FieldsToAsk = answered.ToAsk };
            result = await CallAiAsync(context);
            validated = _validator.Validate(result, context);
        }

        // Settle the transaction on what the provider actually did. A failed provider call is the platform's fault, not
        // the tenant's: the credit is released. If the provider answered, the work is done and the credit stays spent
        // even if something later in this method fails - the provider has already billed the platform for it.
        if (result.ProviderFailed)
        {
            await _aiUsage.FailAsync(transactionId, "The AI provider did not return a usable answer.", ProviderOf(result.ModelUsed), ModelOf(result.ModelUsed), cancellationToken);

            // "No credit left" is the platform's to fix and nobody else would notice it: tell the platform admin (once), not just the log.
            if (_providerAlerts is not null && WhatsAppSalesAutomation.Application.Platform.ProviderBillingErrors.IsAiOutOfFunds(result.FailureStatus, result.FailureText))
                await _providerAlerts.ReportAsync(
                    WhatsAppSalesAutomation.Application.Platform.ProviderNames.ForAi(ProviderOf(result.ModelUsed)),
                    WhatsAppSalesAutomation.Application.Platform.ProviderAlertKinds.OutOfFunds, null, result.FailureText, cancellationToken);
        }
        else
        {
            await _aiUsage.CompleteAsync(transactionId, ProviderOf(result.ModelUsed), ModelOf(result.ModelUsed), result.PromptTokens, result.CompletionTokens, cancellationToken);
            if (_providerAlerts is not null)
                await _providerAlerts.ResolveIfOpenAsync(WhatsAppSalesAutomation.Application.Platform.ProviderNames.ForAi(ProviderOf(result.ModelUsed)), null, cancellationToken);
        }

        if (validated.HasFailures)
        {
            _logger.LogWarning(
                "AI reply validation for conversation {ConversationId} raised: {Failures}",
                conversationId, validated.FailureSummary);
        }

        // Opt-out is handled before anything else the turn might do. A customer who asked us to stop
        // is owed that first, and a promotional reply sent alongside the acknowledgement would be the
        // exact thing they asked us not to do.
        if (validated.OptOutRequested && customer.OptInStatus != OptInStatus.OptedOut)
        {
            customer.OptInStatus = OptInStatus.OptedOut;
            customer.OptOutTimestamp = _dateTime.UtcNow;
            customer.OptOutSource = OptOutSource.AiDetected;

            _logger.LogInformation(
                "AI detected an opt-out from customer {CustomerId} on conversation {ConversationId}",
                customerId, conversationId);
        }

        // Interested but cannot go ahead right now: leave a suggestion for the team to confirm. Never a send, and
        // never a promise - the reply itself was told not to commit to getting back to them.
        if (validated.CannotProceedNow && !validated.OptOutRequested)
        {
            var suggested = await _followUps.SuggestAsync(leadId, validated.CannotProceedReason, validated.FollowUpInMonths, cancellationToken);
            if (suggested)
            {
                _logger.LogInformation(
                    "AI suggested a follow-up for lead {LeadId} on conversation {ConversationId}: {Reason}",
                    leadId, conversationId, validated.CannotProceedReason);
            }
        }

        var accepted = await _qualification.CaptureAsync(
            leadId, inboundMessageId, validated.ExtractedFields, cancellationToken);

        var score = await _scoring.RecomputeAsync(
            leadId,
            new ScoringSignals(
                validated.DetectedIntent,
                validated.BuyingIntentDetected,
                inboundMessage.Text,
                AiInteractionId: null),
            cancellationToken);

        // Switch ON and nothing approved covered a question for the second time running: the clarifying question did not help, so a person takes over.
        var noApprovedKnowledgeAgain = serving
            && validated.Failures.Any(f => f.Code == AiReplyValidator.NoApprovedKnowledgeCode)
            && await PreviousTurnFoundNoApprovedKnowledgeAsync(conversationId, cancellationToken);

        // Escalation is decided here, from validated signals and computed state - never from the
        // model's own sense of whether it did well.
        var escalate =
            noApprovedKnowledgeAgain
            ||
            validated.ConfidenceScore < options.ConfidenceThreshold
            || options.EscalationIntents.Any(i => string.Equals(i, validated.DetectedIntent, StringComparison.OrdinalIgnoreCase))
            || validated.HumanRequested
            || !validated.CanSend
            || (score.IsHot && options.HandoffOnHotLead);

        // Hybrid holds the reply for the agent wherever AI mode would escalate, and for as long as a human
        // is already engaged. Only a reply that is safe to send is worth drafting: a blocked or empty one
        // is the escalation path's job, exactly as in AI mode.
        var draftForAgent = conversation.Mode == ConversationMode.Hybrid
            && validated.CanSend
            && !validated.OptOutRequested
            && !string.IsNullOrWhiteSpace(validated.ResponseText)
            && (escalate || conversation.Status == ConversationStatus.Escalated);

        var interaction = new AiInteraction
        {
            ConversationId = conversationId,
            InboundMessageId = inboundMessageId,
            DetectedIntent = validated.DetectedIntent,
            ConfidenceScore = validated.ConfidenceScore,
            // The accepted fields, not what the model claimed - an audit of what was believed is
            // more useful than an audit of what was asserted.
            ExtractedEntitiesJson = JsonSerializer.Serialize(accepted),
            ProposedResponseText = validated.ResponseText,
            ActionTaken = draftForAgent ? AiActionTaken.Drafted : escalate ? AiActionTaken.Escalated : AiActionTaken.Replied,
            ModelUsed = result.ModelUsed,
            PromptTokens = result.PromptTokens,
            CompletionTokens = result.CompletionTokens,
            LatencyMs = result.LatencyMs,
            CapturedFieldKeysJson = JsonSerializer.Serialize(accepted.Select(a => a.FieldKey)),
            AskedFieldKey = validated.AskedFieldKey,
            BuyingIntentReported = validated.BuyingIntentDetected,
            HumanRequestReported = validated.HumanRequested,
            OptOutReported = validated.OptOutRequested,
            DetectedLanguage = validated.DetectedLanguage
        };
        _context.AiInteractions.Add(interaction);

        // One row per failed check, not a list on the turn. What anyone asks of these is aggregate -
        // which check fires most, is it rising since the prompt changed - and a joined-up string
        // answers that only by being read back out and split again.
        foreach (var failure in validated.Failures)
        {
            _context.AiInteractionValidationFailures.Add(new AiInteractionValidationFailure
            {
                AiInteractionId = interaction.Id,
                Code = failure.Code,
                Blocking = failure.Blocking,
                Detail = Truncate(failure.Detail, MaxValidationDetailChars)
            });
        }

        foreach (var citedChunkId in validated.CitedChunkIds)
        {
            var snippet = groundingChunks.FirstOrDefault(g => g.ChunkId == citedChunkId);
            if (snippet is null)
                continue; // defensive - the validator already dropped ids this turn was not given

            _context.AiInteractionSources.Add(new AiInteractionSource
            {
                AiInteractionId = interaction.Id,
                KnowledgeBaseChunkId = citedChunkId,
                RelevanceScore = snippet.RelevanceScore,
                // For published product knowledge, the item and version are kept on the citation itself: the chunk is replaced by the next publish, the citation is not.
                KnowledgeItemId = snippet.KnowledgeItemId,
                KnowledgeVersionId = snippet.KnowledgeVersionId
            });
        }

        conversation.AiConfidenceLast = validated.ConfidenceScore;
        conversation.LastDetectedIntent = validated.DetectedIntent;
        conversation.Summary = validated.UpdatedSummary;
        if (Enum.TryParse<LeadScoreBand>(score.Band, ignoreCase: true, out var parsedBand))
            conversation.LastLeadScore = parsedBand;

        // The customer's own choice (answer to the language question, or an explicit switch). Detection alone no longer
        // changes it: a customer who chose Hindi and types an English word is still answered in Hindi.
        if (!string.IsNullOrWhiteSpace(validated.ChosenLanguage))
            customer.PreferredLanguage = validated.ChosenLanguage;

        if (escalate)
        {
            conversation.Status = ConversationStatus.Escalated;

            var triggerReason = PickTriggerReason(validated, score, noApprovedKnowledgeAgain);

            // Built before the handoff row, and from this turn's own numbers: score.NewContributions
            // are still on the change tracker at this point, so the builder is handed them rather than
            // left to query a table that does not yet contain them.
            var summary = await _handoffSummary.BuildAsync(
                leadId,
                conversationId,
                new HandoffTurnContext(
                    triggerReason,
                    validated.DetectedIntent,
                    validated.AgentNote,
                    // Only set when validation is what stopped the reply. An escalation on low
                    // confidence or on an escalation intent is not a blocked reply, and saying so
                    // would send the agent looking for a fault that is not there.
                    validated.CanSend ? null : validated.FailureSummary,
                    score.ScoreNumeric,
                    score.Band,
                    score.IsHot,
                    score.HotReason,
                    score.NewContributions.Select(c => new HandoffScoreLine(c.DisplayName, c.Points)).ToList()),
                cancellationToken);

            var handoff = await _handoffs.GetOrCreateOpenHandoffAsync(
                conversationId,
                triggerReason.ToString(),
                BuildHandoffNote(validated, score, plan, draftForAgent),
                summary,
                cancellationToken);

            await _notifications.NotifyNewHandoffAsync(handoff.Id, conversationId, handoff.TriggerReason, cancellationToken);
        }
        else if (validated.OptOutRequested)
        {
            // Nothing promotional goes to someone who just asked us to stop. The opt-out itself was
            // already applied above; staying silent is the whole point.
            _logger.LogInformation(
                "Suppressed AI reply on conversation {ConversationId} because the customer opted out.",
                conversationId);
        }
        else if (draftForAgent)
        {
            // A human is engaged on this conversation; the agent was already told about this message by
            // the inbound webhook, and the draft is waiting on the conversation for them.
            _logger.LogInformation(
                "Held AI reply on conversation {ConversationId} as a draft for the agent (Hybrid mode, handoff open).",
                conversationId);
        }
        else
        {
            await SendAiReplyAsync(conversation, customer, inboundMessageId, validated.ResponseText, cancellationToken);

            // The confirmation really went out (a failed send hands the conversation to a person instead), so the booking is saved to the tenant's
            // list and the business is told: a booking made with the AI is only real if someone is ready for it. Never fails the customer's reply.
            if (validated.NextStepBooked && conversation.Status != ConversationStatus.Escalated && _bookings is not null)
                await _bookings.RecordAsync(conversation.TenantId, conversation.Id, customer.Id, validated.NextStepSummary!, isTest: false, validated.Confirmation, cancellationToken);
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The known/to-ask lists to retry with, or null when the reply asked for nothing that was
    /// already answered. "Answered" means on file already, or stated in this very message with enough
    /// confidence to count (the same floor <see cref="QualificationPlanner"/> uses for "known").</summary>
    private static string ProviderOf(string modelUsed) => modelUsed.Contains(':') ? modelUsed[..modelUsed.IndexOf(':')] : modelUsed;

    private static string ModelOf(string modelUsed) => modelUsed.Contains(':') ? modelUsed[(modelUsed.IndexOf(':') + 1)..] : modelUsed;

    private static (IReadOnlyList<AiCapturedField> Known, IReadOnlyList<AiQualificationField> ToAsk)? AskedWhatWasAlreadyAnswered(
        AiReplyResult result, ValidatedReply validated, QualificationPlan plan, AiOptions options, bool qualificationPaused)
    {
        var asked = result.AskedFieldKey;
        if (qualificationPaused || string.IsNullOrWhiteSpace(asked))
            return null;

        var toldNow = validated.ExtractedFields
            .Where(f => f.Confidence >= options.MinFieldExtractionConfidence && !string.IsNullOrWhiteSpace(f.Value))
            .GroupBy(f => f.FieldKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase);

        var knownKeys = plan.Known.Select(k => k.FieldKey).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!knownKeys.Contains(asked) && !toldNow.ContainsKey(asked))
            return null;

        var known = plan.Known.ToList();
        foreach (var (key, value) in toldNow)
        {
            if (knownKeys.Contains(key))
                continue;

            var field = plan.SchemaFields.FirstOrDefault(f => string.Equals(f.FieldKey, key, StringComparison.OrdinalIgnoreCase));
            known.Add(new AiCapturedField(key, field?.DisplayName ?? key, value));
        }

        var answeredKeys = known.Select(k => k.FieldKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toAsk = plan.SchemaFields
            .Where(f => !answeredKeys.Contains(f.FieldKey))
            .Take(Math.Max(0, options.MaxFieldsToAsk))
            .ToList();

        return (known, toAsk);
    }

    /// <summary>Matches AiInteractionValidationFailure.Detail's column. The detail is there to read a
    /// handful of examples from, not to match on, so losing the tail of a long one costs nothing.</summary>
    private const int MaxValidationDetailChars = 500;

    private static string? Truncate(string? text, int max) =>
        string.IsNullOrWhiteSpace(text) ? null
        : text.Length <= max ? text
        : text[..max];

    /// <summary>The tenant's business as the prompt needs it. Read per turn rather than cached: it
    /// changes rarely, but a tenant who has just corrected their working hours should not have to wait
    /// for a cache to expire before the agent stops quoting the old ones.</summary>
    private async Task<AiBusinessProfile> BuildBusinessProfileAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var tenant = await _context.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, cancellationToken);

        return tenant is null
            // Defensive only: a conversation always has a tenant. A bare profile keeps the agent
            // answering from the knowledge base rather than failing the turn outright.
            ? new AiBusinessProfile("the business", null, null, null, null, null, null, ConversationGoal.Enquiry, false)
            : new AiBusinessProfile(
                tenant.Name,
                string.IsNullOrWhiteSpace(tenant.IndustrySubcategory) ? tenant.Industry : $"{tenant.Industry} ({tenant.IndustrySubcategory})",
                tenant.BusinessLocation,
                tenant.WebsiteUrl,
                tenant.WorkingHours,
                tenant.ProductName,
                tenant.BusinessDescription,
                tenant.AiConversationGoal,
                tenant.AiMayDiscloseLeadScore,
                tenant.AiConversationGoalDetail);
    }

    /// <summary>Whether the AI's previous turn in this conversation also found nothing approved for a question (it asked its one clarifying question then).</summary>
    private async Task<bool> PreviousTurnFoundNoApprovedKnowledgeAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        var previousId = await _context.AiInteractions
            .Where(i => i.ConversationId == conversationId)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => (Guid?)i.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return previousId is { } id
            && await _context.AiInteractionValidationFailures.AnyAsync(f => f.AiInteractionId == id && f.Code == AiReplyValidator.NoApprovedKnowledgeCode, cancellationToken);
    }

    /// <summary>The one-line version, for the queue list where there is room for a sentence and not a
    /// card. The full briefing goes to <see cref="HandoffSummary"/>; this stays because a list row that
    /// reads "AI escalation" and nothing else makes an agent open every item to triage any of them.</summary>
    private static string BuildHandoffNote(ValidatedReply validated, LeadScoreResult score, QualificationPlan plan, bool drafted)
    {
        var parts = new List<string>
        {
            $"intent '{validated.DetectedIntent}'",
            $"confidence {validated.ConfidenceScore:P0}",
            $"score {score.ScoreNumeric} ({score.Band})",
            $"qualified {plan.CapturedCount}/{plan.TotalCount}"
        };

        if (score.IsHot && !string.IsNullOrWhiteSpace(score.HotReason))
            parts.Add($"HOT - {score.HotReason}");

        if (validated.HumanRequested)
            parts.Add("customer asked for a person");

        if (!validated.CanSend)
            parts.Add($"reply blocked ({validated.FailureSummary})");

        if (drafted)
            parts.Add("AI drafted a reply for you to send or edit");

        if (!string.IsNullOrWhiteSpace(validated.AgentNote))
            parts.Add(validated.AgentNote);

        return "AI escalation - " + string.Join("; ", parts);
    }

    /// <summary>
    /// Sends the AI's reply exactly like ConversationService.SendMessageAsync's free-text path
    /// (manually-built Message + IWhatsAppService.SendTextMessageAsync), not by calling that method
    /// directly - it re-validates a DTO and re-checks the customer service window, both pointless here
    /// since InboundWebhookProcessor just set LastInboundMessageAt to now, so the window is trivially
    /// open. If the send itself fails, that is treated as independent of the AI's decision to reply
    /// (AiInteraction.ActionTaken stays Replied - the AI's job was done correctly) and a Handoff is
    /// raised anyway, since the customer is still owed a response that never arrived.
    /// </summary>
    private async Task SendAiReplyAsync(Conversation conversation, Customer customer, Guid inboundMessageId, string responseText, CancellationToken cancellationToken)
    {
        var message = new Message
        {
            CustomerId = customer.Id,
            ConversationId = conversation.Id,
            Direction = MessageDirection.Outbound,
            MessageType = MessageType.Text,
            Text = responseText,
            // Deterministic per inbound message: a retry of this same orchestrator run (should one
            // ever happen) reuses the same key rather than risking a double-send.
            IdempotencyKey = $"ai:{inboundMessageId}",
            Status = MessageStatus.Queued
        };
        _context.Messages.Add(message);

        var result = await _whatsApp.SendTextMessageAsync(customer.PhoneNumberE164, responseText, cancellationToken);
        message.AttemptCount++;

        if (result.Success)
        {
            message.Status = MessageStatus.Sent;
            message.WhatsAppMessageId = result.WhatsAppMessageId;
            message.Provider = result.Provider;
            message.SentAt = _dateTime.UtcNow;
            conversation.LastMessageAt = _dateTime.UtcNow;
        }
        else
        {
            message.Status = MessageStatus.Failed;
            message.FailureReason = result.ErrorMessage;

            conversation.Status = ConversationStatus.Escalated;
            var handoff = await _handoffs.GetOrCreateOpenHandoffAsync(
                conversation.Id,
                nameof(HandoffTriggerReason.RuleTriggered),
                $"AI reply failed to send: {result.ErrorMessage}",
                cancellationToken: cancellationToken);

            await _notifications.NotifyNewHandoffAsync(handoff.Id, conversation.Id, handoff.TriggerReason, cancellationToken);
        }
    }

    /// <summary>Why a human is being brought in, in the order that matters to whoever reads the queue:
    /// an explicit request first, then a customer ready to buy, then the intent, then the catch-all.</summary>
    private static HandoffTriggerReason PickTriggerReason(ValidatedReply validated, LeadScoreResult score, bool noApprovedKnowledgeAgain = false)
    {
        if (validated.HumanRequested)
            return HandoffTriggerReason.CustomerRequested;

        if (score.IsHot)
            return HandoffTriggerReason.HotLead;

        if (!validated.CanSend || noApprovedKnowledgeAgain)
            return HandoffTriggerReason.CannotAnswer;

        return Enum.TryParse<CustomerIntent>(validated.DetectedIntent, ignoreCase: true, out var intent)
            ? intent switch
            {
                CustomerIntent.Complaint => HandoffTriggerReason.Complaint,
                CustomerIntent.HumanRequest => HandoffTriggerReason.CustomerRequested,
                CustomerIntent.Negotiation => HandoffTriggerReason.Negotiation,
                CustomerIntent.Support => HandoffTriggerReason.ComplexTechnical,
                CustomerIntent.PurchaseIntent or CustomerIntent.Booking or CustomerIntent.DemoRequest
                    or CustomerIntent.AppointmentRequest or CustomerIntent.SiteVisit
                    => HandoffTriggerReason.HotLead,
                _ => HandoffTriggerReason.LowConfidence
            }
            : HandoffTriggerReason.LowConfidence;
    }
}
