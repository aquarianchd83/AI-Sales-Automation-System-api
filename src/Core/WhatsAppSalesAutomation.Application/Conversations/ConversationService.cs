using WhatsAppSalesAutomation.Application.MessageTemplates;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Compliance;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.Customers;
using WhatsAppSalesAutomation.Application.Quota;
using WhatsAppSalesAutomation.Domain.Entities.Conversations;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Conversations;

public class ConversationService : IConversationService
{
    private readonly IApplicationDbContext _context;
    private readonly IMediaStorageService? _mediaStorage;
    private readonly IDateTimeProvider _dateTime;
    private readonly IWhatsAppService _whatsApp;
    private readonly ITenantConfigOverrideProvider _tenantConfig;
    private readonly IValidator<ChangeConversationModeRequest> _modeValidator;
    private readonly IValidator<SendConversationMessageRequest> _sendValidator;
    private readonly IQuotaGate _quota;

    private readonly ITemplateSendPolicy? _templatePolicy;

    private readonly WhatsAppSalesAutomation.Application.Platform.IProviderAlertService? _providerAlerts;

    public ConversationService(
        IApplicationDbContext context,
        IDateTimeProvider dateTime,
        IWhatsAppService whatsApp,
        ITenantConfigOverrideProvider tenantConfig,
        IValidator<ChangeConversationModeRequest> modeValidator,
        IValidator<SendConversationMessageRequest> sendValidator,
        IQuotaGate quota,
        IMediaStorageService? mediaStorage = null,
        ITemplateSendPolicy? templatePolicy = null,
        WhatsAppSalesAutomation.Application.Platform.IProviderAlertService? providerAlerts = null)
    {
        _providerAlerts = providerAlerts;
        _templatePolicy = templatePolicy;
        _quota = quota;
        _mediaStorage = mediaStorage;
        _context = context;
        _dateTime = dateTime;
        _whatsApp = whatsApp;
        _tenantConfig = tenantConfig;
        _modeValidator = modeValidator;
        _sendValidator = sendValidator;
    }

    public async Task<PagedResult<ConversationDto>> GetPagedAsync(PagedRequest request, string? status = null, CancellationToken cancellationToken = default)
    {
        var query =
            from c in _context.Conversations.AsNoTracking()
            join cust in _context.Customers.AsNoTracking() on c.CustomerId equals cust.Id
            select new { Conversation = c, Customer = cust };

        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<ConversationStatus>(status, ignoreCase: true, out var parsedStatus))
                throw Invalid("status", $"Status must be one of: {string.Join(", ", Enum.GetNames<ConversationStatus>())}.");

            query = query.Where(x => x.Conversation.Status == parsedStatus);
        }

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            // Match customers first (over the narrow customer index), then keep the rows whose customer matched.
            var matchingCustomerIds = CustomerSearch.Matching(_context.Customers, request.Search).Select(c => c.Id);
            query = query.Where(x => matchingCustomerIds.Contains(x.Customer.Id));
        }

        var rows = await query
            // "ActivityAt" is the persisted COALESCE(LastMessageAt, CreatedAt) column (see ConversationConfiguration), so the
            // newest-activity-first order comes straight off the (TenantId[, Status], ActivityAt) index instead of a sort.
            .ApplySort(request, q => q.OrderByDescending(x => EF.Property<DateTime>(x.Conversation, "ActivityAt")), x => x.Conversation.Id,
                ("customer", x => (x.Customer.FirstName ?? "") + " " + (x.Customer.LastName ?? "")),
                ("status", x => x.Conversation.Status),
                ("mode", x => x.Conversation.Mode),
                ("leadScore", x => x.Conversation.LastLeadScore),
                ("lastMessageAt", x => x.Conversation.LastMessageAt),
                ("lastInboundMessageAt", x => x.Conversation.LastInboundMessageAt))
            .Skip((request.Page - 1) * request.PageSize)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var totalCount = await query.CountForPageAsync(request, rows.Count, cancellationToken);

        var items = rows.Select(x => x.Conversation.ToDto(x.Customer)).ToList();

        return new PagedResult<ConversationDto>(items, totalCount, request.Page, request.PageSize);
    }

    public async Task<ConversationDto> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var row = await (
                from c in _context.Conversations
                join cust in _context.Customers on c.CustomerId equals cust.Id
                where c.Id == id
                select new { Conversation = c, Customer = cust })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(nameof(Conversation), id);

        return row.Conversation.ToDto(row.Customer) with { SuggestedReply = await GetSuggestedReplyAsync(id, cancellationToken) };
    }

    /// <summary>The newest AI draft on the conversation, unless a message went out after it - at that point
    /// the agent has dealt with the moment and the draft is stale.</summary>
    private async Task<string?> GetSuggestedReplyAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        var draft = await _context.AiInteractions.AsNoTracking()
            .Where(i => i.ConversationId == conversationId && i.ActionTaken == AiActionTaken.Drafted)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => new { i.ProposedResponseText, i.CreatedAt })
            .FirstOrDefaultAsync(cancellationToken);

        if (draft is null || string.IsNullOrWhiteSpace(draft.ProposedResponseText))
            return null;

        var answered = await _context.Messages.AnyAsync(
            m => m.ConversationId == conversationId && m.Direction == MessageDirection.Outbound && m.CreatedAt >= draft.CreatedAt,
            cancellationToken);

        return answered ? null : draft.ProposedResponseText;
    }

    public async Task<PagedResult<ConversationMessageDto>> GetMessagesAsync(Guid conversationId, PagedRequest request, CancellationToken cancellationToken = default)
    {
        var exists = await _context.Conversations.AnyAsync(c => c.Id == conversationId, cancellationToken);
        if (!exists)
            throw new NotFoundException(nameof(Conversation), conversationId);

        var query = _context.Messages.AsNoTracking().Where(m => m.ConversationId == conversationId);

        var rows = await query
            .OrderByDescending(m => m.CreatedAt)
            .Skip((request.Page - 1) * request.PageSize)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var totalCount = await query.CountForPageAsync(request, rows.Count, cancellationToken);

        return new PagedResult<ConversationMessageDto>(rows.Select(m => m.ToDto()).ToList(), totalCount, request.Page, request.PageSize);
    }

    public async Task<PagedResult<ConversationMessageDto>> GetMessagesByCustomerIdAsync(Guid customerId, PagedRequest request, CancellationToken cancellationToken = default)
    {
        var customerExists = await _context.Customers.AnyAsync(c => c.Id == customerId, cancellationToken);
        if (!customerExists)
            throw new NotFoundException(nameof(Customer), customerId);

        var conversationId = await GetOrCreateActiveConversationIdAsync(customerId, cancellationToken);
        return await GetMessagesAsync(conversationId, request, cancellationToken);
    }

    public async Task<ConversationDto> ChangeModeAsync(Guid id, ChangeConversationModeRequest request, CancellationToken cancellationToken = default)
    {
        await _modeValidator.ValidateAndThrowAsync(request, cancellationToken);

        var conversation = await FindOrThrowAsync(id, cancellationToken);
        conversation.Mode = Enum.Parse<ConversationMode>(request.Mode, ignoreCase: true);

        await _context.SaveChangesAsync(cancellationToken);

        return await GetByIdAsync(id, cancellationToken);
    }

    public async Task<ConversationDto> AssignAsync(Guid id, AssignConversationRequest request, CancellationToken cancellationToken = default)
    {
        var conversation = await FindOrThrowAsync(id, cancellationToken);
        conversation.AssignedAgentId = request.AgentId;

        await _context.SaveChangesAsync(cancellationToken);

        return await GetByIdAsync(id, cancellationToken);
    }

    public async Task<ConversationDto> CloseAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var conversation = await FindOrThrowAsync(id, cancellationToken);
        conversation.Status = ConversationStatus.Closed;
        conversation.ClosedAt = _dateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);

        return await GetByIdAsync(id, cancellationToken);
    }

    public async Task<ConversationDto> GetOrCreateByCustomerIdAsync(Guid customerId, CancellationToken cancellationToken = default)
    {
        var customerExists = await _context.Customers.AnyAsync(c => c.Id == customerId, cancellationToken);
        if (!customerExists)
            throw new NotFoundException(nameof(Customer), customerId);

        var conversationId = await GetOrCreateActiveConversationIdAsync(customerId, cancellationToken);
        return await GetByIdAsync(conversationId, cancellationToken);
    }

    public async Task<Guid> GetOrCreateActiveConversationIdAsync(Guid customerId, CancellationToken cancellationToken = default)
    {
        var existingId = await _context.Conversations
            .Where(c => c.CustomerId == customerId && c.Status != ConversationStatus.Closed)
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (existingId.HasValue)
            return existingId.Value;

        var conversation = new Conversation { CustomerId = customerId };
        _context.Conversations.Add(conversation);
        await _context.SaveChangesAsync(cancellationToken);

        return conversation.Id;
    }

    public async Task<ConversationMessageDto> SendMessageAsync(Guid id, SendConversationMessageRequest request, Guid sentByUserId, CancellationToken cancellationToken = default)
    {
        await _sendValidator.ValidateAndThrowAsync(request, cancellationToken);

        var conversation = await FindOrThrowAsync(id, cancellationToken);
        var customer = await _context.Customers.FirstOrDefaultAsync(c => c.Id == conversation.CustomerId, cancellationToken)
            ?? throw new NotFoundException(nameof(Customer), conversation.CustomerId);

        if (customer.OptInStatus == OptInStatus.OptedOut)
            throw new ConflictException("Customer has opted out - no messages can be sent, template or otherwise.");

        string resolvedText;
        string? templateName = null;
        TemplateCategory? templateCategory = null;
        string languageCode = "en";
        string? headerImageUrl = null;
        IReadOnlyList<string> parameterValues = Array.Empty<string>();

        if (!string.IsNullOrWhiteSpace(request.Text))
        {
            // Resolved per call (not once per DI scope) - merges this tenant's Messaging:* overrides,
            // if any, over the platform default. See ITenantConfigOverrideProvider's own doc comment.
            var options = await _tenantConfig.GetMessagingOptionsAsync(cancellationToken);
            var windowHours = options.CustomerServiceWindowHours;
            var windowOpen = conversation.LastInboundMessageAt is { } lastInbound &&
                lastInbound.AddHours(windowHours) >= _dateTime.UtcNow;

            if (!windowOpen)
                throw new ConflictException(
                    $"The {windowHours}-hour customer service window is closed (or this customer has never messaged in) - send an approved template instead.");

            resolvedText = request.Text.Trim();
        }
        else
        {
            var template = await _context.MessageTemplates.FirstOrDefaultAsync(t => t.Id == request.MessageTemplateId, cancellationToken)
                ?? throw new NotFoundException(nameof(MessageTemplate), request.MessageTemplateId!.Value);

            if (!_templatePolicy.CanSend(template))
                throw new ConflictException($"The message \"{template.Name}\" {TemplateAccountScope.WhyNotSendable(template)}, so it cannot be sent. Choose another message.");

            // The same gate every other template sender uses. An agent could previously send a template to a
            // customer who had never opted in; now no consent record, no template.
            var gate = TemplateSendGate.Evaluate(customer, template.Category);
            if (!gate.Allowed)
                throw new ConflictException($"This template cannot be sent: {gate.Reason}");

            var limits = await SendLimits.CheckAsync(
                _context, customer.TenantId, customer.Id, template.Category, await _tenantConfig.GetMessagingOptionsAsync(cancellationToken), _dateTime.UtcNow, cancellationToken);
            if (!limits.Allowed)
                throw new ConflictException($"This template cannot be sent: {limits.Reason}");

            var (text, values) = TemplatePlaceholderResolver.Resolve(template.BodyText, customer);
            resolvedText = text;
            parameterValues = values;
            templateName = template.WhatsAppTemplateName;
            templateCategory = template.Category;
            languageCode = template.Language;
            headerImageUrl = await TemplateHeaderImage.ResolveUrlAsync(_context, template, cancellationToken, _mediaStorage);
        }

        var idempotencyKey = $"agent:{Guid.NewGuid()}";

        // A template send is billable, so it spends prepaid quota first. A free-form reply inside the customer
        // service window costs nothing and is never gated. Told plainly to the agent - they can see the balance.
        if (templateCategory is { } category &&
            !await _quota.TryConsumeWhatsAppTemplateAsync(conversation.TenantId, category, $"wa:{idempotencyKey}:1", idempotencyKey, cancellationToken))
            throw new ConflictException("Your WhatsApp message quota is used up. Buy credits or wait for your plan to renew to send template messages.");

        var message = new Message
        {
            CustomerId = customer.Id,
            ConversationId = conversation.Id,
            Direction = MessageDirection.Outbound,
            MessageType = templateName is null ? MessageType.Text : MessageType.Template,
            Text = resolvedText,
            TemplateName = templateName,
            // Not the campaign {CampaignCustomerId}:step{N} scheme - an agent reply has neither. A
            // fresh guid per send is enough: nothing auto-retries an agent-typed message the way the
            // campaign pipeline retries a queued send, so there is no redelivery to stay idempotent
            // against in the first place.
            IdempotencyKey = idempotencyKey,
            Status = MessageStatus.Queued
        };
        _context.Messages.Add(message);
        await _context.SaveChangesAsync(cancellationToken);

        var result = templateName is null
            ? await _whatsApp.SendTextMessageAsync(customer.PhoneNumberE164, resolvedText, cancellationToken)
            : await _whatsApp.SendTemplateMessageAsync(customer.PhoneNumberE164, templateName, languageCode, parameterValues, headerImageUrl, cancellationToken);

        message.AttemptCount++;

        if (result.Success)
        {
            message.Status = MessageStatus.Sent;
            message.WhatsAppMessageId = result.WhatsAppMessageId;
            message.Provider = result.Provider;
            message.SentAt = _dateTime.UtcNow;
        }
        else
        {
            message.Status = MessageStatus.Failed;
            message.FailureReason = result.ErrorMessage;

            // An agent's reply refused for lack of Meta payment: tell the platform admin and the tenant now, not only when a campaign hits it too.
            if (_providerAlerts is not null && WhatsAppSalesAutomation.Application.Platform.ProviderBillingErrors.IsMetaPaymentBlocked(result.ErrorMessage))
                await _providerAlerts.ReportAsync(
                    WhatsAppSalesAutomation.Application.Platform.ProviderNames.MetaWhatsApp,
                    WhatsAppSalesAutomation.Application.Platform.ProviderAlertKinds.PaymentBlocked, conversation.TenantId, result.ErrorMessage, cancellationToken);

            if (templateCategory is not null)
                await _quota.ReleaseAsync(conversation.TenantId, $"wa:{idempotencyKey}:1", cancellationToken);
        }

        conversation.LastMessageAt = _dateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);

        // Returned regardless of send success - the agent needs to see a Failed message in the
        // transcript, not just a generic error toast with no record of what was attempted.
        return message.ToDto();
    }

    private async Task<Conversation> FindOrThrowAsync(Guid id, CancellationToken cancellationToken) =>
        await _context.Conversations.FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            ?? throw new NotFoundException(nameof(Conversation), id);

    private static FluentValidation.ValidationException Invalid(string property, string message) =>
        new(new[] { new FluentValidation.Results.ValidationFailure(property, message) });
}
