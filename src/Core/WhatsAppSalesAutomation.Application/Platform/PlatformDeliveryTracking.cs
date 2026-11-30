using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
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
    DateTime? ReadAtUtc);

public record DeliveryTrackingPageDto(IReadOnlyList<DeliveryTrackingRowDto> Items, int Total, int Page, int PageSize);

public record DeliveryTrackingSummaryDto(int Total, int Queued, int SentNoReceipt, int Delivered, int Read, int Failed, int NotSentYet);

public record DeliveryTrackingCampaignOptionDto(Guid Id, string Name);

public record DeliveryTrackingQuery(Guid? TenantId, Guid? CampaignId, string? Status, DateTime? FromUtc, DateTime? ToUtc, string? Search, int Page = 1, int PageSize = 50);

public interface IPlatformDeliveryTrackingService
{
    Task<DeliveryTrackingPageDto> ListAsync(DeliveryTrackingQuery query, CancellationToken cancellationToken);

    Task<DeliveryTrackingSummaryDto> SummaryAsync(DeliveryTrackingQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeliveryTrackingCampaignOptionDto>> CampaignsAsync(Guid? tenantId, CancellationToken cancellationToken);
}

/// <summary>Meta's error codes (stored on the message as "[code] detail") in plain words.</summary>
public static class DeliveryFailureReasons
{
    private static readonly Regex CodePattern = new(@"^\[(\d+)\]\s*(.*)$", RegexOptions.Singleline | RegexOptions.Compiled);

    public static (string? Code, string? Detail) Split(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);
        var m = CodePattern.Match(raw.Trim());
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Value) : (null, raw.Trim());
    }

    public static string Explain(string? code) => code switch
    {
        "131026" => "Message customer tak nahi pahunch sakta: shayad ye number WhatsApp par nahi hai, ya customer ne naye terms accept nahi kiye, ya WhatsApp purana hai.",
        "131047" or "470" => "Customer ne pichhle 24 ghante me reply nahi kiya, isliye sirf approved template chal sakta hai, free text nahi.",
        "131049" => "WhatsApp ne ye message customer ko dikhana theek nahi samjha (is customer ko pehle se bahut marketing messages mil chuke hain). Kuch din baad dobara try karein.",
        "131050" => "Customer ne is business ke marketing messages band kar rakhe hain (opted out).",
        "131051" => "Is type ka message WhatsApp support nahi karta.",
        "131052" or "131053" => "Message ki photo/video/file WhatsApp download ya process nahi kar paya.",
        "131056" => "Ek hi customer ko bahut jaldi-jaldi messages gaye, WhatsApp ne thodi der rok diya. Apne-aap dobara chalega.",
        "130429" or "131048" or "80007" => "Bahut zyada messages ek saath bheje gaye, WhatsApp ne speed limit laga di hai. Thodi der baad apne-aap chalega.",
        "131031" or "131030" or "131045" or "131005" => "Tenant ka WhatsApp account lock, restricted ya sahi se registered nahi hai. WhatsApp connection check karein.",
        "131042" => "Meta account me payment ka masla hai (payment method missing ya credit khatam). Meta Business Manager me check karein.",
        "132000" or "132012" => "Template me diye gaye variables (naam, details) template se match nahi karte.",
        "132001" => "Ye template Meta par maujood nahi hai (delete ya galat naam).",
        "132005" or "132007" or "132016" => "Meta ne template ko rok diya hai (policy ya disabled). Template badal kar dobara approve karwayein.",
        "132015" => "Template Meta ne pause kar diya hai (kharab quality feedback). Tab tak message nahi ja sakta.",
        "133010" => "Tenant ka WhatsApp number Meta par registered nahi hai.",
        "190" or "102" or "10" or "200" => "Tenant ka WhatsApp access token expire ya galat hai. WhatsApp connection dobara jodna hoga.",
        "100" => "WhatsApp ne request galat maani (kuch detail ya number format theek nahi).",
        "368" => "WhatsApp ne is account ko policy ki wajah se kuch der ke liye block kiya hai.",
        "131000" or "131016" or "131057" => "WhatsApp ki taraf se temporary dikkat aayi. Kuch der baad dobara try hoga.",
        _ => "WhatsApp ne message reject kiya. Neeche ka asli error dekhein.",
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

        if (string.Equals(q.Status, "notsent", StringComparison.OrdinalIgnoreCase))
            return await ListNotSentAsync(q, page, size, cancellationToken);

        var query = Messages(q, applyStatus: true);
        var total = await query.CountAsync(cancellationToken);
        var rows = await query.OrderByDescending(m => m.CreatedAt).Skip((page - 1) * size).Take(size)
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

    private async Task<DeliveryTrackingPageDto> ListNotSentAsync(DeliveryTrackingQuery q, int page, int size, CancellationToken cancellationToken)
    {
        var query = NotSent(q);
        var total = await query.CountAsync(cancellationToken);
        var rows = await query.OrderByDescending(cc => cc.CreatedAt).Skip((page - 1) * size).Take(size)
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
                ? $"Message ka content taiyar nahi hai: {r.StoppedReason}. Template approve hote hi apne-aap chala jayega."
                : "Abhi tak bheja nahi gaya. Ya to customer ki sahmati (consent) poori nahi, ya message credits khatam, ya daily limit; tenant ke Campaign page par exact wajah dikhti hai.";
            return new DeliveryTrackingRowDto(
                r.Id, r.TenantId, tenants.GetValueOrDefault(r.TenantId, "-"), r.CampaignId, campaigns.GetValueOrDefault(r.CampaignId),
                FullName(cust?.FirstName, cust?.LastName), DeliveryFailureReasons.MaskPhone(cust?.PhoneNumberE164),
                0, null, "NotSent", "NotSentYet", reason, "Hamare system me ruka hai (WhatsApp tak gaya hi nahi)", null, r.StoppedReason,
                0, r.CreatedAt, null, null, null);
        }).ToList();

        return new DeliveryTrackingPageDto(items, total, page, size);
    }

    public async Task<DeliveryTrackingSummaryDto> SummaryAsync(DeliveryTrackingQuery q, CancellationToken cancellationToken)
    {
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
                        ? "WhatsApp ne pehli koshish me message nahi liya, hamara system dobara try karega."
                        : "Message abhi bhejne ki line me hai, ya bhejte waqt rukawat aayi.",
                    "Hamare queue me", null, failureReason);
            case MessageStatus.Sent:
                return ("WaitingForReceipt",
                    "WhatsApp ne message le liya, par customer ke phone tak pahunchne ki receipt abhi nahi aayi. Phone band ho sakta hai ya internet nahi; phone on hote hi pahunch jata hai.",
                    "WhatsApp (Meta) ke paas hai, delivery receipt ka wait", null, null);
            default:
                var (code, detail) = DeliveryFailureReasons.Split(failureReason);
                if (code is not null)
                    return ("RejectedByWhatsApp", DeliveryFailureReasons.Explain(code), $"WhatsApp (Meta) ne reject kiya, error {code}", code, detail);
                return ("FailedOnOurSide", failureReason ?? "Message nahi gaya, wajah record nahi hui.", "Hamare system me fail hua (WhatsApp ke jawab se pehle)", null, failureReason);
        }
    }
}
