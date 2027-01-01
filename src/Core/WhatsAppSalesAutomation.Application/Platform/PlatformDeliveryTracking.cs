using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Platform;

/// <summary>One campaign message row. <see cref="Stage"/> says where it is stuck, <see cref="Reason"/> says why in plain words.</summary>
public record DeliveryTrackingRowDto(
    Guid Id,
    Guid TenantId,
    string TenantName,
    Guid? CampaignId,
    string? CampaignName,
    string CustomerName,
    string MaskedPhone,
    int? StepNumber,
    string? TemplateName,
    string Status,
    string Stage,
    string? Reason,
    string? Where,
    string? ProviderCode,
    string? RawReason,
    int AttemptCount,
    DateTime CreatedAtUtc,
    DateTime? SentAtUtc,
    DateTime? DeliveredAtUtc,
    DateTime? ReadAtUtc,
    string? Source = null,
    string? SentBy = null);

public record DeliveryTrackingPageDto(IReadOnlyList<DeliveryTrackingRowDto> Items, int Total, int Page, int PageSize);

public record DeliveryTrackingSummaryDto(int Total, int Queued, int SentNoReceipt, int Delivered, int Read, int Failed, int NotSentYet);

/// <summary>One step in a message's history. <see cref="Step"/> is Queued, Sent, Delivered, Read or Failed; <see cref="AtUtc"/> is UTC.</summary>
public record DeliveryHistoryEventDto(string Step, DateTime AtUtc, string? Note, bool IsFailure = false);

public record DeliveryHistoryDto(string Status, IReadOnlyList<DeliveryHistoryEventDto> Events);

public record DeliveryTrackingCampaignOptionDto(Guid Id, string Name);

public record DeliveryTrackingQuery(Guid? TenantId, Guid? CampaignId, string? Status, DateTime? FromUtc, DateTime? ToUtc, string? Search, int Page = 1, int PageSize = 50, string? Source = null, string? SortBy = null, string? SortDir = null)
{
    /// <summary>True for messages the platform sent from its own WhatsApp number (notices, admin chat), false for tenants' campaign messages.</summary>
    public bool IsPlatform => string.Equals(Source, "platform", StringComparison.OrdinalIgnoreCase) || IsTest;

    /// <summary>True for the Test Message tab: the "send a test message" sends of tenants and the platform admin.</summary>
    public bool IsTest => string.Equals(Source, "test", StringComparison.OrdinalIgnoreCase);
}

public interface IPlatformDeliveryTrackingService
{
    Task<DeliveryTrackingPageDto> ListAsync(DeliveryTrackingQuery query, CancellationToken cancellationToken);

    Task<DeliveryTrackingSummaryDto> SummaryAsync(DeliveryTrackingQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeliveryTrackingCampaignOptionDto>> CampaignsAsync(Guid? tenantId, CancellationToken cancellationToken);

    /// <summary>The status steps of one message (Queued, Sent, Delivered, Read, Failed) with their times, or null when it does not exist.
    /// <paramref name="platform"/> looks the message up among the platform's own notices and chat messages instead of campaign messages.</summary>
    Task<DeliveryHistoryDto?> HistoryAsync(Guid messageId, bool platform, CancellationToken cancellationToken);

    /// <summary>Permanently removes one outbound message record (and with it its tracking row). Returns false when it does not exist.
    /// <paramref name="platform"/> looks among the platform's own notices and chat messages instead of campaign messages.</summary>
    Task<bool> DeleteAsync(Guid messageId, bool platform, CancellationToken cancellationToken);
}

/// <summary>Meta's error codes (stored on the message as "[code] detail") in plain words.</summary>
public static class DeliveryFailureReasons
{
    private static readonly Regex CodePattern = new(@"^\[(\d+)\]\s*(.*)$", RegexOptions.Singleline | RegexOptions.Compiled);

    // Meta's own wording, e.g. "(#131037) WhatsApp provided number needs display name approval...": a message typed in the inbox
    // keeps this form, while a webhook failure is stored as "[code] detail".
    private static readonly Regex HashCodePattern = new(@"^\(#(\d+)\)\s*(.*)$", RegexOptions.Singleline | RegexOptions.Compiled);

    public static (string? Code, string? Detail) Split(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);
        var m = CodePattern.Match(raw.Trim());
        if (!m.Success)
            m = HashCodePattern.Match(raw.Trim());
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Value) : (null, raw.Trim());
    }

    /// <summary>The plain-words reason for a stored failure text, or null when there is none to show (no text, or a code we do not know).</summary>
    public static string? ExplainRaw(string? raw)
    {
        var (code, _) = Split(raw);
        if (code is null)
            return null;
        var text = Explain(code);
        return text.StartsWith("WhatsApp rejected the message. See", StringComparison.Ordinal) ? null : text;
    }

    public static string Explain(string? code) => code switch
    {
        "131026" => "The message cannot reach this customer: the number may not be on WhatsApp, the customer may not have accepted WhatsApp's new terms, or their WhatsApp app is out of date.",
        "131047" or "470" => "The customer has not replied in the last 24 hours, so only an approved template can be sent, not free text.",
        "131049" => "WhatsApp chose not to deliver this message because this customer has already received many marketing messages. Try again in a few days.",
        "131050" => "The customer has switched off marketing messages from this business (opted out).",
        "131051" => "WhatsApp does not support this type of message.",
        "131052" or "131053" => "WhatsApp could not download or process the photo, video or file in the message.",
        "131056" => "Too many messages went to the same customer too quickly, so WhatsApp paused them for a while. It will be tried again automatically.",
        "130429" or "131048" or "80007" => "Too many messages were sent at once, so WhatsApp applied a speed limit. It will continue by itself after a short while.",
        "131037" => "The display name of this WhatsApp number has not been approved by Meta yet, so free-text messages cannot be sent. Check the display name status in Meta (WhatsApp Manager > Phone numbers), wait for approval, then try again.",
        "131030" => "This phone number is not on the allowed recipients list of the Meta app, which is still in test mode. Add the number in Meta (WhatsApp > API setup > To), or switch the app to Live, then try again.",
        "131031" or "131045" or "131005" => "The tenant's WhatsApp account is locked, restricted or not registered properly. Check the WhatsApp connection.",
        "131042" => "Meta could not send this message because the WhatsApp Business Account has no payment method or its Meta credit is used up. Ask your admin to add a payment method or top up credit at Meta (WhatsApp Manager > Payment settings), then try again.",
        "132000" or "132012" => "The values filled into the template (name, details) do not match what the template expects.",
        "132001" => "This template does not exist on Meta (it was deleted or the name is wrong).",
        "132005" or "132007" or "132016" => "Meta has blocked this template (policy or disabled). Change the template and get it approved again.",
        "132015" => "Meta has paused this template because of poor quality feedback. Messages cannot go out until it is active again.",
        "133010" => "The tenant's WhatsApp number is not registered on Meta.",
        "190" or "102" or "10" or "200" => "The tenant's WhatsApp access token has expired or is wrong. The WhatsApp connection must be set up again.",
        "100" => "WhatsApp rejected the request as invalid (a detail or the number format is wrong).",
        "368" => "WhatsApp has blocked this account for a while because of a policy issue.",
        "131000" or "131016" or "131057" => "WhatsApp had a temporary problem. It will be tried again shortly.",
        _ => "WhatsApp rejected the message. See the original error below.",
    };

    public static string MaskPhone(string? phone)
    {
        // Keep only the country-code prefix and the last 4 digits.
        if (string.IsNullOrEmpty(phone) || phone.Length < 9)
            return phone ?? string.Empty;
        return $"{phone[..3]}{new string('•', phone.Length - 7)}{phone[^4..]}";
    }
}

public class PlatformDeliveryTrackingService : IPlatformDeliveryTrackingService
{
    private const int MaxPageSize = 100;
    private readonly IApplicationDbContext _context;

    public PlatformDeliveryTrackingService(IApplicationDbContext context) => _context = context;

    private IQueryable<Domain.Entities.Messaging.Message> Messages(DeliveryTrackingQuery q, bool applyStatus)
    {
        var query = _context.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.Direction == MessageDirection.Outbound && m.CampaignCustomerId != null);
        if (q.TenantId is { } tid)
            query = query.Where(m => m.TenantId == tid);
        if (q.CampaignId is { } cid)
            query = query.Where(m => _context.CampaignCustomers.IgnoreQueryFilters().Any(cc => cc.Id == m.CampaignCustomerId && cc.CampaignId == cid));
        if (q.FromUtc is { } from)
            query = query.Where(m => m.CreatedAt >= from);
        if (q.ToUtc is { } to)
            query = query.Where(m => m.CreatedAt < to);
        var term = q.Search?.Trim();
        if (!string.IsNullOrEmpty(term))
            query = query.Where(m => _context.Customers.IgnoreQueryFilters().Any(c => c.Id == m.CustomerId &&
                (c.PhoneNumberE164.Contains(term) || (c.FirstName != null && c.FirstName.Contains(term)) || (c.LastName != null && c.LastName.Contains(term)))));
        if (applyStatus && !string.IsNullOrEmpty(q.Status))
        {
            query = q.Status.ToLowerInvariant() switch
            {
                "queued" => query.Where(m => m.Status == MessageStatus.Queued),
                "sent" => query.Where(m => m.Status == MessageStatus.Sent),
                "delivered" => query.Where(m => m.Status == MessageStatus.Delivered),
                "read" => query.Where(m => m.Status == MessageStatus.Read),
                "failed" => query.Where(m => m.Status == MessageStatus.Failed),
                // Everything that has not reached the customer yet.
                "notdelivered" => query.Where(m => m.Status == MessageStatus.Queued || m.Status == MessageStatus.Sent || m.Status == MessageStatus.Failed),
                _ => query,
            };
        }
        return query;
    }

    /// <summary>Customers attached to a campaign whose first message never went out (no consent / no approved template / no credits yet).</summary>
    private IQueryable<Domain.Entities.Campaigns.CampaignCustomer> NotSent(DeliveryTrackingQuery q)
    {
        var query = _context.CampaignCustomers.IgnoreQueryFilters().AsNoTracking()
            .Where(cc => cc.CurrentStepNumber < 0 &&
                         (cc.Status == CampaignCustomerStatus.Pending || cc.Status == CampaignCustomerStatus.WaitingForContent) &&
                         _context.Campaigns.IgnoreQueryFilters().Any(c => c.Id == cc.CampaignId && c.Status == CampaignStatus.Running));
        if (q.TenantId is { } tid)
            query = query.Where(cc => cc.TenantId == tid);
        if (q.CampaignId is { } cid)
            query = query.Where(cc => cc.CampaignId == cid);
        if (q.FromUtc is { } from)
            query = query.Where(cc => cc.CreatedAt >= from);
        if (q.ToUtc is { } to)
            query = query.Where(cc => cc.CreatedAt < to);
        var term = q.Search?.Trim();
        if (!string.IsNullOrEmpty(term))
            query = query.Where(cc => _context.Customers.IgnoreQueryFilters().Any(c => c.Id == cc.CustomerId &&
                (c.PhoneNumberE164.Contains(term) || (c.FirstName != null && c.FirstName.Contains(term)) || (c.LastName != null && c.LastName.Contains(term)))));
        return query;
    }

    public async Task<DeliveryTrackingPageDto> ListAsync(DeliveryTrackingQuery q, CancellationToken cancellationToken)
    {
        var page = Math.Max(1, q.Page);
        var size = Math.Clamp(q.PageSize <= 0 ? 50 : q.PageSize, 1, MaxPageSize);

        if (q.IsPlatform)
            return await ListPlatformAsync(q, page, size, cancellationToken);

        if (string.Equals(q.Status, "notsent", StringComparison.OrdinalIgnoreCase))
            return await ListNotSentAsync(q, page, size, cancellationToken);

        var query = Messages(q, applyStatus: true);
        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .ApplySort(q.SortBy, q.SortDir, o => o.OrderByDescending(m => m.CreatedAt), m => m.Id,
                ("time", m => m.CreatedAt),
                ("tenant", m => _context.Tenants.IgnoreQueryFilters().Where(t => t.Id == m.TenantId).Select(t => t.Name).FirstOrDefault()),
                ("campaign", m => _context.CampaignCustomers.IgnoreQueryFilters().Where(cc => cc.Id == m.CampaignCustomerId)
                    .Select(cc => _context.Campaigns.IgnoreQueryFilters().Where(c => c.Id == cc.CampaignId).Select(c => c.Name).FirstOrDefault()).FirstOrDefault()),
                ("customer", m => _context.Customers.IgnoreQueryFilters().Where(c => c.Id == m.CustomerId).Select(c => c.FirstName + " " + c.LastName).FirstOrDefault()),
                ("message", m => m.TemplateName),
                ("status", m => m.Status))
            .Skip((page - 1) * size).Take(size)
            .Select(m => new
            {
                m.Id, m.TenantId, m.CustomerId, m.CampaignCustomerId, m.CampaignStepNumber, m.TemplateName, m.Status, m.FailureReason,
                m.AttemptCount, m.NextAttemptAt, m.CreatedAt, m.SentAt, m.DeliveredAt, m.ReadAt,
            }).ToListAsync(cancellationToken);

        var customerIds = rows.Select(r => r.CustomerId).Distinct().ToList();
        var customers = await _context.Customers.IgnoreQueryFilters().AsNoTracking().Where(c => customerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.PhoneNumberE164 }).ToDictionaryAsync(c => c.Id, cancellationToken);
        var ccIds = rows.Where(r => r.CampaignCustomerId != null).Select(r => r.CampaignCustomerId!.Value).Distinct().ToList();
        var ccToCampaign = await _context.CampaignCustomers.IgnoreQueryFilters().AsNoTracking().Where(cc => ccIds.Contains(cc.Id))
            .Select(cc => new { cc.Id, cc.CampaignId }).ToDictionaryAsync(cc => cc.Id, cc => cc.CampaignId, cancellationToken);
        var campaignIds = ccToCampaign.Values.Distinct().ToList();
        var campaigns = await _context.Campaigns.IgnoreQueryFilters().AsNoTracking().Where(c => campaignIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);
        var tenants = await TenantNamesAsync(rows.Select(r => r.TenantId).Distinct().ToList(), cancellationToken);

        var items = rows.Select(r =>
        {
            customers.TryGetValue(r.CustomerId, out var cust);
            Guid? campaignId = r.CampaignCustomerId is { } ccid && ccToCampaign.TryGetValue(ccid, out var cp) ? cp : null;
            var (stage, reason, where, code, raw) = Describe(r.Status, r.FailureReason, r.NextAttemptAt, r.SentAt);
            return new DeliveryTrackingRowDto(
                r.Id, r.TenantId, tenants.GetValueOrDefault(r.TenantId, "-"), campaignId,
                campaignId is { } id ? campaigns.GetValueOrDefault(id) : null,
                FullName(cust?.FirstName, cust?.LastName), DeliveryFailureReasons.MaskPhone(cust?.PhoneNumberE164),
                r.CampaignStepNumber, r.TemplateName, r.Status.ToString(), stage, reason, where, code, raw,
                r.AttemptCount, r.CreatedAt, r.SentAt, r.DeliveredAt, r.ReadAt);
        }).ToList();

        return new DeliveryTrackingPageDto(items, total, page, size);
    }

    /// <summary>Messages the platform sent from its own WhatsApp number: billing and quota notices, template test sends, admin chat. These live with the
    /// platform's conversations, not with a tenant's campaigns, and their status is kept up to date by the same delivery webhook.</summary>
    private IQueryable<Domain.Entities.Platform.PlatformConversationMessage> PlatformMessages(DeliveryTrackingQuery q, bool applyStatus)
    {
        var query = _context.PlatformConversationMessages.AsNoTracking().Where(m => m.Direction == MessageDirection.Outbound && m.IsTest == q.IsTest);
        // A campaign belongs to a tenant's own sending, so asking for one campaign can never match a platform message.
        if (q.CampaignId is not null)
            return query.Where(m => false);
        if (q.TenantId is { } tid)
            query = query.Where(m => (m.IsTest ? m.TestTenantId : m.Conversation!.TenantId) == tid);
        if (q.FromUtc is { } from)
            query = query.Where(m => m.SentAtUtc >= from);
        if (q.ToUtc is { } to)
            query = query.Where(m => m.SentAtUtc < to);
        var term = q.Search?.Trim();
        if (!string.IsNullOrEmpty(term))
            query = query.Where(m => m.Conversation!.PhoneE164.Contains(term) || (m.Conversation.ContactName != null && m.Conversation.ContactName.Contains(term)) ||
                _context.Tenants.IgnoreQueryFilters().Any(t => t.Name.Contains(term) && t.Id == (m.IsTest ? m.TestTenantId : m.Conversation.TenantId)));
        if (applyStatus && !string.IsNullOrEmpty(q.Status))
        {
            query = q.Status.ToLowerInvariant() switch
            {
                "queued" => query.Where(m => m.Status == MessageStatus.Queued),
                "sent" => query.Where(m => m.Status == MessageStatus.Sent),
                "delivered" => query.Where(m => m.Status == MessageStatus.Delivered),
                "read" => query.Where(m => m.Status == MessageStatus.Read),
                "failed" => query.Where(m => m.Status == MessageStatus.Failed),
                "notdelivered" => query.Where(m => m.Status == MessageStatus.Queued || m.Status == MessageStatus.Sent || m.Status == MessageStatus.Failed),
                "notsent" => query.Where(m => false), // "never sent" is a campaign idea
                _ => query,
            };
        }
        return query;
    }

    private async Task<DeliveryTrackingPageDto> ListPlatformAsync(DeliveryTrackingQuery q, int page, int size, CancellationToken cancellationToken)
    {
        var query = PlatformMessages(q, applyStatus: true);
        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .ApplySort(q.SortBy, q.SortDir, o => o.OrderByDescending(m => m.SentAtUtc), m => m.Id,
                ("time", m => m.SentAtUtc),
                ("tenant", m => _context.Tenants.IgnoreQueryFilters().Where(t => t.Id == (m.IsTest ? m.TestTenantId : m.Conversation!.TenantId)).Select(t => t.Name).FirstOrDefault()),
                ("campaign", m => _context.Tenants.IgnoreQueryFilters().Where(t => t.Id == (m.IsTest ? m.TestTenantId : m.Conversation!.TenantId)).Select(t => t.Name).FirstOrDefault()),
                ("customer", m => m.Conversation!.ContactName ?? m.Conversation.PhoneE164),
                ("message", m => m.TemplateName),
                ("status", m => m.Status))
            .Skip((page - 1) * size).Take(size)
            .Select(m => new
            {
                m.Id, m.TemplateName, m.Status, m.ErrorMessage, m.WhatsAppMessageId, m.SentAtUtc, m.SentByEmail, m.TestSource,
                Phone = m.Conversation!.PhoneE164, ContactName = m.Conversation.ContactName, TenantId = m.IsTest ? m.TestTenantId : m.Conversation.TenantId, m.IsTest,
            }).ToListAsync(cancellationToken);

        var tenantIds = rows.Where(r => r.TenantId != null).Select(r => r.TenantId!.Value).Distinct().ToList();
        var tenants = await TenantNamesAsync(tenantIds, cancellationToken);

        var items = rows.Select(r =>
        {
            var tenantName = r.TenantId is { } t ? tenants.GetValueOrDefault(t, "-") : "(number not linked to a tenant)";
            var (stage, reason, where, code, raw) = DescribePlatform(r.Status, r.ErrorMessage, r.WhatsAppMessageId);
            var sentBy = r.TestSource is { Length: > 0 } ts ? ts : r.SentByEmail is { Length: > 0 } email ? $"Platform admin ({email})" : "Automatic notice or test";
            return new DeliveryTrackingRowDto(
                r.Id, r.TenantId ?? Guid.Empty, tenantName, null, null,
                r.IsTest || string.IsNullOrWhiteSpace(r.ContactName) ? tenantName : r.ContactName!, DeliveryFailureReasons.MaskPhone(r.Phone),
                null, r.TemplateName, r.Status.ToString(), stage, reason, where, code, raw,
                1, r.SentAtUtc, r.Status == MessageStatus.Queued ? null : r.SentAtUtc, null, null, q.IsTest ? "Test" : "Platform", sentBy);
        }).ToList();

        return new DeliveryTrackingPageDto(items, total, page, size);
    }

    private static readonly Regex ErrorCodeInText = new(@"[\[(]#?(\d{3,6})[\])]", RegexOptions.Compiled);

    /// <summary>Where a platform message is and why, in plain words. Pure so it can be tested.</summary>
    public static (string Stage, string? Reason, string? Where, string? Code, string? Raw) DescribePlatform(
        MessageStatus status, string? errorMessage, string? whatsAppMessageId)
    {
        if (status != MessageStatus.Failed)
        {
            var (stage, reason, where, code, raw) = Describe(status, null, null, null);
            if (status == MessageStatus.Queued)
                return (stage, "The message has not been handed to WhatsApp yet.", where, code, raw);
            if (status == MessageStatus.Sent)
                return (stage, "WhatsApp accepted the message, but there is no receipt yet that it reached the tenant's phone. The phone may be off or offline; it arrives once the phone is back on.", where, code, raw);
            return (stage, reason, where, code, raw);
        }

        var found = errorMessage is null ? null : ErrorCodeInText.Match(errorMessage);
        var errorCode = found is { Success: true } ? found.Groups[1].Value : null;
        // The platform chat page words Meta's 24-hour-window error without its code.
        if (errorCode is null && errorMessage?.Contains("24-hour window", StringComparison.OrdinalIgnoreCase) == true)
            errorCode = "131047";
        if (errorCode is not null)
            return ("RejectedByWhatsApp", DeliveryFailureReasons.Explain(errorCode), $"Rejected by WhatsApp (Meta), error {errorCode}", errorCode, errorMessage);
        if (string.IsNullOrEmpty(whatsAppMessageId))
            return ("FailedOnOurSide", errorMessage ?? "The message was not sent and no reason was recorded.", "Failed in our system (before WhatsApp responded)", null, errorMessage);
        return ("RejectedByWhatsApp", errorMessage ?? "WhatsApp reported that the message could not be delivered.", "Rejected by WhatsApp (Meta)", null, errorMessage);
    }

    private async Task<DeliveryTrackingPageDto> ListNotSentAsync(DeliveryTrackingQuery q, int page, int size, CancellationToken cancellationToken)
    {
        var query = NotSent(q);
        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .ApplySort(q.SortBy, q.SortDir, o => o.OrderByDescending(cc => cc.CreatedAt), cc => cc.Id,
                ("time", cc => cc.CreatedAt),
                ("tenant", cc => _context.Tenants.IgnoreQueryFilters().Where(t => t.Id == cc.TenantId).Select(t => t.Name).FirstOrDefault()),
                ("campaign", cc => _context.Campaigns.IgnoreQueryFilters().Where(c => c.Id == cc.CampaignId).Select(c => c.Name).FirstOrDefault()),
                ("customer", cc => _context.Customers.IgnoreQueryFilters().Where(c => c.Id == cc.CustomerId).Select(c => c.FirstName + " " + c.LastName).FirstOrDefault()),
                ("status", cc => cc.Status))
            .Skip((page - 1) * size).Take(size)
            .Select(cc => new { cc.Id, cc.TenantId, cc.CampaignId, cc.CustomerId, cc.Status, cc.StoppedReason, cc.CreatedAt })
            .ToListAsync(cancellationToken);

        var customerIds = rows.Select(r => r.CustomerId).Distinct().ToList();
        var customers = await _context.Customers.IgnoreQueryFilters().AsNoTracking().Where(c => customerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.PhoneNumberE164 }).ToDictionaryAsync(c => c.Id, cancellationToken);
        var campaignIds = rows.Select(r => r.CampaignId).Distinct().ToList();
        var campaigns = await _context.Campaigns.IgnoreQueryFilters().AsNoTracking().Where(c => campaignIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);
        var tenants = await TenantNamesAsync(rows.Select(r => r.TenantId).Distinct().ToList(), cancellationToken);

        var items = rows.Select(r =>
        {
            customers.TryGetValue(r.CustomerId, out var cust);
            var reason = r.Status == CampaignCustomerStatus.WaitingForContent
                ? $"The message content is not ready: {r.StoppedReason}. It will go out by itself once the template is approved."
                : "Not sent yet. Either the customer's consent is incomplete, message credits have run out, or a daily limit was reached. The exact reason is shown on the tenant's Campaign page.";
            return new DeliveryTrackingRowDto(
                r.Id, r.TenantId, tenants.GetValueOrDefault(r.TenantId, "-"), r.CampaignId, campaigns.GetValueOrDefault(r.CampaignId),
                FullName(cust?.FirstName, cust?.LastName), DeliveryFailureReasons.MaskPhone(cust?.PhoneNumberE164),
                0, null, "NotSent", "NotSentYet", reason, "Held in our system (never reached WhatsApp)", null, r.StoppedReason,
                0, r.CreatedAt, null, null, null);
        }).ToList();

        return new DeliveryTrackingPageDto(items, total, page, size);
    }

    public async Task<DeliveryTrackingSummaryDto> SummaryAsync(DeliveryTrackingQuery q, CancellationToken cancellationToken)
    {
        if (q.IsPlatform)
        {
            var platformCounts = await PlatformMessages(q, applyStatus: false).GroupBy(m => m.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
            int PlatformOf(MessageStatus s) => platformCounts.FirstOrDefault(c => c.Status == s)?.Count ?? 0;
            return new DeliveryTrackingSummaryDto(platformCounts.Sum(c => c.Count), PlatformOf(MessageStatus.Queued), PlatformOf(MessageStatus.Sent),
                PlatformOf(MessageStatus.Delivered), PlatformOf(MessageStatus.Read), PlatformOf(MessageStatus.Failed), 0);
        }

        var counts = await Messages(q, applyStatus: false).GroupBy(m => m.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        int Of(MessageStatus s) => counts.FirstOrDefault(c => c.Status == s)?.Count ?? 0;
        var notSent = await NotSent(q).CountAsync(cancellationToken);
        return new DeliveryTrackingSummaryDto(counts.Sum(c => c.Count), Of(MessageStatus.Queued), Of(MessageStatus.Sent),
            Of(MessageStatus.Delivered), Of(MessageStatus.Read), Of(MessageStatus.Failed), notSent);
    }

    public async Task<IReadOnlyList<DeliveryTrackingCampaignOptionDto>> CampaignsAsync(Guid? tenantId, CancellationToken cancellationToken)
    {
        var query = _context.Campaigns.IgnoreQueryFilters().AsNoTracking().AsQueryable();
        if (tenantId is { } tid)
            query = query.Where(c => c.TenantId == tid);
        return await query.OrderByDescending(c => c.CreatedAt).Take(500)
            .Select(c => new DeliveryTrackingCampaignOptionDto(c.Id, c.Name)).ToListAsync(cancellationToken);
    }

    public async Task<DeliveryHistoryDto?> HistoryAsync(Guid messageId, bool platform, CancellationToken cancellationToken)
    {
        if (platform)
        {
            var p = await _context.PlatformConversationMessages.AsNoTracking()
                .Where(m => m.Id == messageId && m.Direction == MessageDirection.Outbound)
                .Select(m => new { m.Status, m.ErrorMessage, m.WhatsAppMessageId, m.SentAtUtc, m.DeliveredAtUtc, m.ReadAtUtc, m.FailedAtUtc, m.UpdatedAt })
                .FirstOrDefaultAsync(cancellationToken);
            if (p is null)
                return null;
            var (_, reason, _, code, raw) = DescribePlatform(p.Status, p.ErrorMessage, p.WhatsAppMessageId);
            var sent = p.Status == MessageStatus.Queued ? null : (DateTime?)p.SentAtUtc;
            // A failure recorded before failure times were kept falls back to the last time the row changed.
            var failedAt = p.FailedAtUtc ?? (p.Status == MessageStatus.Failed ? p.UpdatedAt ?? p.SentAtUtc : null);
            return BuildHistory(p.Status, p.SentAtUtc, p.Status == MessageStatus.Failed && string.IsNullOrEmpty(p.WhatsAppMessageId) ? null : sent,
                p.DeliveredAtUtc, p.ReadAtUtc, failedAt, FailureNote(reason, code, raw));
        }

        var m = await Messages(new DeliveryTrackingQuery(null, null, null, null, null, null), applyStatus: false)
            .Where(x => x.Id == messageId)
            .Select(x => new { x.Status, x.FailureReason, x.NextAttemptAt, x.CreatedAt, x.SentAt, x.DeliveredAt, x.ReadAt, x.UpdatedAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (m is null)
            return null;
        var (_, why, _, errCode, rawReason) = Describe(m.Status, m.FailureReason, m.NextAttemptAt, m.SentAt);
        var failed = m.Status == MessageStatus.Failed ? m.UpdatedAt ?? m.CreatedAt : (DateTime?)null;
        return BuildHistory(m.Status, m.CreatedAt, m.SentAt, m.DeliveredAt, m.ReadAt, failed, FailureNote(why, errCode, rawReason));
    }

    public async Task<bool> DeleteAsync(Guid messageId, bool platform, CancellationToken cancellationToken)
    {
        if (platform)
        {
            var p = await _context.PlatformConversationMessages
                .FirstOrDefaultAsync(m => m.Id == messageId && m.Direction == MessageDirection.Outbound, cancellationToken);
            if (p is null)
                return false;
            _context.PlatformConversationMessages.Remove(p);
        }
        else
        {
            var m = await _context.Messages.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == messageId && x.Direction == MessageDirection.Outbound && x.CampaignCustomerId != null, cancellationToken);
            if (m is null)
                return false;
            _context.Messages.Remove(m);
        }
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static string? FailureNote(string? reason, string? code, string? raw)
        => reason is null ? null : code is null ? reason : $"{reason} (WhatsApp error {code}{(string.IsNullOrWhiteSpace(raw) ? string.Empty : ": " + raw)})";

    /// <summary>Turns the stored times into the ordered steps of a message's life. Pure so it can be tested.
    /// A step with no recorded time is left out; a Read message that has no Delivered time still shows Delivered at its read time.</summary>
    public static DeliveryHistoryDto BuildHistory(MessageStatus status, DateTime queuedAt, DateTime? sentAt, DateTime? deliveredAt, DateTime? readAt, DateTime? failedAt, string? failureNote)
    {
        static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
        var events = new List<DeliveryHistoryEventDto> { new("Queued", Utc(queuedAt), "Message created in our system") };
        if (sentAt is { } s)
            events.Add(new("Sent", Utc(s), "Accepted by WhatsApp"));
        if (deliveredAt is { } d)
            events.Add(new("Delivered", Utc(d), "Reached the customer's phone"));
        else if (readAt is { } rd && status == MessageStatus.Read)
            events.Add(new("Delivered", Utc(rd), "Reached the customer's phone"));
        if (readAt is { } r)
            events.Add(new("Read", Utc(r), "Opened by the customer"));
        if (status == MessageStatus.Failed && failedAt is { } f)
            events.Add(new("Failed", Utc(f), failureNote ?? "The message could not be delivered.", IsFailure: true));
        return new DeliveryHistoryDto(status.ToString(), events.OrderBy(e => e.AtUtc).ToList());
    }

    private async Task<Dictionary<Guid, string>> TenantNamesAsync(List<Guid> ids, CancellationToken cancellationToken)
        => await _context.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, cancellationToken);

    private static string FullName(string? first, string? last)
    {
        var name = string.Join(" ", new[] { first, last }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return name.Length == 0 ? "(no name)" : name;
    }

    /// <summary>Where a message is and why, for the admin. Pure so it can be tested.</summary>
    public static (string Stage, string? Reason, string? Where, string? Code, string? Raw) Describe(
        MessageStatus status, string? failureReason, DateTime? nextAttemptAt, DateTime? sentAt)
    {
        switch (status)
        {
            case MessageStatus.Read:
            case MessageStatus.Delivered:
                return ("Done", null, null, null, null);
            case MessageStatus.Queued:
                return ("OurQueue",
                    nextAttemptAt is not null
                        ? "WhatsApp did not accept the message on the first attempt. Our system will try again."
                        : "The message is waiting in the send queue, or something got in the way while sending.",
                    "In our queue", null, failureReason);
            case MessageStatus.Sent:
                return ("WaitingForReceipt",
                    "WhatsApp accepted the message, but there is no receipt yet that it reached the customer's phone. The phone may be off or offline; it arrives once the phone is back on.",
                    "With WhatsApp (Meta), waiting for the delivery receipt", null, null);
            default:
                var (code, detail) = DeliveryFailureReasons.Split(failureReason);
                if (code is not null)
                    return ("RejectedByWhatsApp", DeliveryFailureReasons.Explain(code), $"Rejected by WhatsApp (Meta), error {code}", code, detail);
                return ("FailedOnOurSide", failureReason ?? "The message was not sent and no reason was recorded.", "Failed in our system (before WhatsApp responded)", null, failureReason);
        }
    }
}
