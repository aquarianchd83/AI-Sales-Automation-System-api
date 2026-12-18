using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Ai.Tasks;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.Tenancy;
using WhatsAppSalesAutomation.Domain.Entities.Billing;
using WhatsAppSalesAutomation.Domain.Entities.Platform;
using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Quota;

/// <summary>
/// See <see cref="IQuotaLedgerService"/>. The shape of every operation is the same: open the tenant's
/// "book" for one quota type (wallet, unprocessed grants, expiry applied), change grants and post
/// ledger entries against it, set the wallet from the running total, save once. The wallet row's
/// concurrency token turns a race into a retry rather than a double spend.
/// </summary>
public class QuotaLedgerService : IQuotaLedgerService
{
    public const int CreditValidityMonths = 12;

    /// <summary>Plan credits never expire (the plan never does), so their grant runs to a date nobody reaches.</summary>
    public static readonly DateTime NeverExpires = new(2999, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    private const int MaxAttempts = 5;

    private readonly IApplicationDbContext _context;
    private readonly IDateTimeProvider _dateTime;

    public QuotaLedgerService(IApplicationDbContext context, IDateTimeProvider dateTime)
    {
        _context = context;
        _dateTime = dateTime;
    }

    public async Task<IReadOnlyList<QuotaBalanceDto>> GetBalancesAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;
        var live = await _context.QuotaGrants.IgnoreQueryFilters()
            .Where(g => g.TenantId == tenantId && g.ExpiredProcessedAtUtc == null && g.ExpiresAtUtc > now)
            .OrderBy(g => g.ExpiresAtUtc).ThenBy(g => g.Origin)
            .ToListAsync(cancellationToken);

        return new[] { QuotaType.Credits }
            .Select(type =>
            {
                var ofType = live.Where(g => g.QuotaType == type).ToList();
                var grants = ofType.Where(g => g.UnitsRemaining > 0)
                    .Select(g => new QuotaGrantDto(g.Id, g.Origin, g.UnitsGranted, g.UnitsRemaining, g.ExpiresAtUtc))
                    .ToList();
                return new QuotaBalanceDto(type, grants.Sum(g => g.UnitsRemaining), ofType.Sum(g => g.UnitsGranted), grants);
            })
            .ToList();
    }

    public Task<bool> GrantPlanCreditsAsync(Guid tenantId, decimal units, string operationKey, string note, QuotaGrantOrigin origin, Guid? paymentId = null, CancellationToken cancellationToken = default) =>
        WithRetryAsync(async () =>
        {
            if (units <= 0 || await HasEntryAsync(tenantId, operationKey, QuotaEntryType.Allocation, cancellationToken))
                return false;

            var now = _dateTime.UtcNow;
            var book = await OpenAsync(tenantId, QuotaType.Credits, now, cancellationToken);
            var grant = NewGrant(tenantId, QuotaType.Credits, origin, units, now, NeverExpires, paymentId);
            _context.QuotaGrants.Add(grant);
            book.Grants.Add(grant);
            Post(book, QuotaEntryType.Allocation, units, grant.Id, operationKey, paymentId is null ? "Plan" : "Payment", paymentId?.ToString(), note, null, now);
            book.Wallet.Balance = book.Running;

            await _context.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);

    public Task GrantCreditsAsync(Guid tenantId, CreditPack pack, Guid paymentId, DateTime purchasedAtUtc, CancellationToken cancellationToken = default) =>
        WithRetryAsync(async () =>
        {
            var operationKey = $"purchase:{paymentId}";
            if (await HasEntryAsync(tenantId, operationKey, QuotaEntryType.Purchase, cancellationToken))
                return true;

            var now = _dateTime.UtcNow;
            var book = await OpenAsync(tenantId, QuotaType.Credits, now, cancellationToken);
            var grant = NewGrant(tenantId, QuotaType.Credits, QuotaGrantOrigin.CreditPurchase, pack.Units, purchasedAtUtc, purchasedAtUtc.AddMonths(CreditValidityMonths), paymentId);
            _context.QuotaGrants.Add(grant);
            book.Grants.Add(grant);
            Post(book, QuotaEntryType.Purchase, pack.Units, grant.Id, operationKey, "Payment", paymentId.ToString(), pack.Name, null, now);
            book.Wallet.Balance = book.Running;

            await _context.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);

    /// <summary>
    /// Credits a tenant's wallet with <paramref name="credits"/> bought by a wallet top-up. The wallet is the same single credit wallet a credit pack
    /// feeds (a purchase grant, valid <see cref="CreditValidityMonths"/> months, so a refund can claw it back), and the ledger entry is keyed by
    /// <paramref name="transactionId"/> - calling this twice for one top-up writes one entry and returns false the second time.
    /// </summary>
    /// <param name="paymentId">The <c>Payment</c> row for the money received.</param>
    /// <param name="note">Where it came from, e.g. "Razorpay wallet top-up pay_...".</param>
    public Task<bool> GrantTopUpAsync(Guid tenantId, decimal credits, Guid transactionId, Guid paymentId, string note, CancellationToken cancellationToken = default)
    {
        if (credits <= 0)
            throw new ArgumentOutOfRangeException(nameof(credits), "A top-up must add a positive number of credits.");

        return WithRetryAsync(async () =>
        {
            var operationKey = $"topup:{transactionId}";
            if (await HasEntryAsync(tenantId, operationKey, QuotaEntryType.Purchase, cancellationToken))
                return false;

            var now = _dateTime.UtcNow;
            var book = await OpenAsync(tenantId, QuotaType.Credits, now, cancellationToken);
            var grant = NewGrant(tenantId, QuotaType.Credits, QuotaGrantOrigin.CreditPurchase, credits, now, now.AddMonths(CreditValidityMonths), paymentId);
            _context.QuotaGrants.Add(grant);
            book.Grants.Add(grant);
            Post(book, QuotaEntryType.Purchase, credits, grant.Id, operationKey, "Payment", paymentId.ToString(), note, null, now);
            book.Wallet.Balance = book.Running;

            await _context.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }

    public async Task<ConsumeResult> ConsumeAsync(ConsumeRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Units <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "Units must be positive.");

        return await WithRetryAsync(async () =>
        {
            var previous = await _context.QuotaLedgerEntries.IgnoreQueryFilters()
                .Where(e => e.TenantId == request.TenantId && e.OperationKey == request.OperationKey && e.EntryType == QuotaEntryType.Consumption)
                .ToListAsync(cancellationToken);
            if (previous.Count > 0)
            {
                var already = -previous.Sum(e => e.UnitsDelta);
                return new ConsumeResult(request.Units, already, previous.OrderBy(e => e.OccurredAtUtc).Last().BalanceAfter, already >= request.Units, AlreadyApplied: true);
            }

            var now = _dateTime.UtcNow;
            var book = await OpenAsync(request.TenantId, request.QuotaType, now, cancellationToken);
            var available = book.Live(now).Sum(g => g.UnitsRemaining);
            var take = request.AllowPartial ? Math.Min(request.Units, available) : (available >= request.Units ? request.Units : 0m);

            if (take > 0)
                Draw(book, take, QuotaEntryType.Consumption, request.OperationKey, request.ReferenceType, request.ReferenceId, request.Note, null, now, request.Feature);

            book.Wallet.Balance = book.Running;
            await _context.SaveChangesAsync(cancellationToken);

            return new ConsumeResult(request.Units, take, book.Running, take >= request.Units, AlreadyApplied: false);
        }, cancellationToken);
    }

    public Task<bool> ReverseConsumptionAsync(Guid tenantId, string operationKey, CancellationToken cancellationToken = default) =>
        WithRetryAsync(async () =>
        {
            var reversalKey = $"rev:{operationKey}";
            if (await HasEntryAsync(tenantId, reversalKey, QuotaEntryType.ConsumptionReversal, cancellationToken))
                return true;

            var spent = await _context.QuotaLedgerEntries.IgnoreQueryFilters()
                .Where(e => e.TenantId == tenantId && e.OperationKey == operationKey && e.EntryType == QuotaEntryType.Consumption)
                .ToListAsync(cancellationToken);
            if (spent.Count == 0)
                return false;

            var now = _dateTime.UtcNow;
            var book = await OpenAsync(tenantId, spent[0].QuotaType, now, cancellationToken);
            foreach (var entry in spent)
            {
                // A grant that has expired since is gone - the units were never going to be usable.
                var grant = book.Grants.FirstOrDefault(g => g.Id == entry.GrantId);
                if (grant is null)
                    continue;

                var back = -entry.UnitsDelta;
                grant.UnitsRemaining += back;
                Post(book, QuotaEntryType.ConsumptionReversal, back, grant.Id, reversalKey, entry.ReferenceType, entry.ReferenceId, "Reversal of " + operationKey, null, now, entry.Feature);
            }

            book.Wallet.Balance = book.Running;
            await _context.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);

    public Task AdjustAsync(Guid tenantId, QuotaType quotaType, decimal unitsDelta, string reason, Guid actorUserId, int validForDays = 365, CancellationToken cancellationToken = default)
    {
        // There is one wallet: an adjustment of any older quota type adjusts it.
        quotaType = QuotaType.Credits;
        if (unitsDelta == 0)
            throw new ArgumentOutOfRangeException(nameof(unitsDelta), "An adjustment must change something.");
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("An adjustment needs a reason.", nameof(reason));

        var operationKey = $"adjust:{Guid.NewGuid()}";

        return WithRetryAsync(async () =>
        {
            var now = _dateTime.UtcNow;
            var book = await OpenAsync(tenantId, quotaType, now, cancellationToken);

            if (unitsDelta > 0)
            {
                var grant = NewGrant(tenantId, quotaType, QuotaGrantOrigin.Adjustment, unitsDelta, now, now.AddDays(validForDays), null);
                _context.QuotaGrants.Add(grant);
                book.Grants.Add(grant);
                Post(book, QuotaEntryType.AdjustmentCredit, unitsDelta, grant.Id, operationKey, "Admin", null, reason, actorUserId, now);
            }
            else
            {
                var take = -unitsDelta;
                if (book.Live(now).Sum(g => g.UnitsRemaining) < take)
                    throw new ConflictException("The tenant doesn't have that many units left to remove.");
                Draw(book, take, QuotaEntryType.AdjustmentDebit, operationKey, "Admin", null, reason, actorUserId, now);
            }

            book.Wallet.Balance = book.Running;
            await _context.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }

    public Task<decimal> ClawBackCreditsAsync(Guid tenantId, Guid paymentId, decimal units, string reason, Guid? actorUserId, CancellationToken cancellationToken = default) =>
        ClawBackAsync(tenantId, paymentId, units, $"clawback:{Guid.NewGuid()}", idempotent: false, reason, actorUserId, cancellationToken);

    /// <summary>
    /// Takes back the refunded share of a wallet top-up's credits, at most once per <paramref name="operationKey"/>: a second call with the same key
    /// (the same refund reported again, by another webhook or a redelivery) writes nothing and returns 0.
    /// </summary>
    public Task<decimal> ClawBackTopUpAsync(Guid tenantId, Guid paymentId, decimal units, string operationKey, string reason, CancellationToken cancellationToken = default) =>
        ClawBackAsync(tenantId, paymentId, units, operationKey, idempotent: true, reason, null, cancellationToken);

    private async Task<decimal> ClawBackAsync(
        Guid tenantId, Guid paymentId, decimal units, string operationKey, bool idempotent, string reason, Guid? actorUserId, CancellationToken cancellationToken)
    {
        return await WithRetryAsync(async () =>
        {
            if (idempotent && await HasEntryAsync(tenantId, operationKey, QuotaEntryType.RefundClawback, cancellationToken))
                return 0m;

            var target = await _context.QuotaGrants.IgnoreQueryFilters()
                .FirstOrDefaultAsync(g => g.TenantId == tenantId && g.PaymentId == paymentId && g.Origin == QuotaGrantOrigin.CreditPurchase, cancellationToken);
            if (target is null)
                return 0m;

            var now = _dateTime.UtcNow;
            var book = await OpenAsync(tenantId, target.QuotaType, now, cancellationToken);
            var grant = book.Grants.FirstOrDefault(g => g.Id == target.Id);
            var take = grant is null ? 0m : Math.Min(units, grant.UnitsRemaining);
            if (grant is null || take <= 0)
                return 0m;

            grant.UnitsRemaining -= take;
            Post(book, QuotaEntryType.RefundClawback, -take, grant.Id, operationKey, "Payment", paymentId.ToString(), reason, actorUserId, now);
            book.Wallet.Balance = book.Running;
            await _context.SaveChangesAsync(cancellationToken);
            return take;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<PaymentGrantUsage>> GetPaymentGrantUsageAsync(Guid tenantId, Guid paymentId, CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;
        var grants = await _context.QuotaGrants.IgnoreQueryFilters()
            .Where(g => g.TenantId == tenantId && g.PaymentId == paymentId)
            .ToListAsync(cancellationToken);

        return grants
            .Select(g => new PaymentGrantUsage(
                g.QuotaType, g.Origin, g.UnitsGranted,
                g.ExpiredProcessedAtUtc is null && g.ExpiresAtUtc > now ? g.UnitsRemaining : 0m,
                g.ExpiresAtUtc))
            .ToList();
    }

    public Task<decimal> HoldForRefundAsync(Guid tenantId, Guid paymentId, Guid refundRequestId, CancellationToken cancellationToken = default) =>
        WithRetryAsync(async () =>
        {
            var operationKey = $"refund-hold:{refundRequestId}";
            var existing = await _context.QuotaLedgerEntries.IgnoreQueryFilters()
                .Where(e => e.TenantId == tenantId && e.OperationKey == operationKey && e.EntryType == QuotaEntryType.RefundHold)
                .ToListAsync(cancellationToken);
            if (existing.Count > 0)
                return -existing.Sum(e => e.UnitsDelta);

            var now = _dateTime.UtcNow;
            var targets = await _context.QuotaGrants.IgnoreQueryFilters()
                .Where(g => g.TenantId == tenantId && g.PaymentId == paymentId)
                .Select(g => new { g.Id, g.QuotaType })
                .ToListAsync(cancellationToken);

            var held = 0m;
            foreach (var type in targets.Select(t => t.QuotaType).Distinct())
            {
                var book = await OpenAsync(tenantId, type, now, cancellationToken);
                foreach (var target in targets.Where(t => t.QuotaType == type))
                {
                    var grant = book.Grants.FirstOrDefault(g => g.Id == target.Id);
                    if (grant is null || grant.UnitsRemaining <= 0)
                        continue;

                    var take = grant.UnitsRemaining;
                    grant.UnitsRemaining = 0;
                    held += take;
                    Post(book, QuotaEntryType.RefundHold, -take, grant.Id, operationKey, "RefundRequest", refundRequestId.ToString(), "Held while a refund request is reviewed", null, now);
                }

                book.Wallet.Balance = book.Running;
            }

            await _context.SaveChangesAsync(cancellationToken);
            return held;
        }, cancellationToken);

    public Task<decimal> ReleaseRefundHoldAsync(Guid tenantId, Guid refundRequestId, decimal keepFraction, CancellationToken cancellationToken = default) =>
        WithRetryAsync(async () =>
        {
            var holdKey = $"refund-hold:{refundRequestId}";
            var releaseKey = $"refund-release:{refundRequestId}";
            if (await HasEntryAsync(tenantId, releaseKey, QuotaEntryType.RefundRelease, cancellationToken))
                return 0m;

            var holds = await _context.QuotaLedgerEntries.IgnoreQueryFilters()
                .Where(e => e.TenantId == tenantId && e.OperationKey == holdKey && e.EntryType == QuotaEntryType.RefundHold)
                .ToListAsync(cancellationToken);
            if (holds.Count == 0)
                return 0m;

            var now = _dateTime.UtcNow;
            var keep = Math.Clamp(keepFraction, 0m, 1m);
            var released = 0m;

            foreach (var type in holds.Select(h => h.QuotaType).Distinct())
            {
                var book = await OpenAsync(tenantId, type, now, cancellationToken);
                foreach (var hold in holds.Where(h => h.QuotaType == type))
                {
                    // A grant that has expired since is gone - those units were never going to be usable again.
                    var grant = book.Grants.FirstOrDefault(g => g.Id == hold.GrantId);
                    var back = Math.Round(-hold.UnitsDelta * (1m - keep), 4);
                    if (grant is null || back <= 0)
                        continue;

                    grant.UnitsRemaining += back;
                    released += back;
                    Post(book, QuotaEntryType.RefundRelease, back, grant.Id, releaseKey, "RefundRequest", refundRequestId.ToString(), keep == 0m ? "Refund not going ahead" : "Unapproved share of a partial refund", null, now);
                }

                book.Wallet.Balance = book.Running;
            }

            await _context.SaveChangesAsync(cancellationToken);
            return released;
        }, cancellationToken);

    public async Task<int> ExpireDueAsync(CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;
        var due = await _context.QuotaGrants.IgnoreQueryFilters()
            .Where(g => g.ExpiredProcessedAtUtc == null && g.ExpiresAtUtc <= now)
            .Select(g => new { g.TenantId, g.QuotaType })
            .Distinct()
            .ToListAsync(cancellationToken);

        var processed = 0;
        foreach (var pair in due)
        {
            // Opening the book applies the expiry - that is all this pass has to do for each pair.
            processed += await WithRetryAsync(async () =>
            {
                var book = await OpenAsync(pair.TenantId, pair.QuotaType, _dateTime.UtcNow, cancellationToken);
                book.Wallet.Balance = book.Running;
                await _context.SaveChangesAsync(cancellationToken);
                return book.ExpiredCount;
            }, cancellationToken);
        }

        return processed;
    }

    public async Task<PagedResult<QuotaLedgerEntryDto>> GetLedgerAsync(Guid tenantId, QuotaLedgerQuery query, CancellationToken cancellationToken = default)
    {
        var entries = _context.QuotaLedgerEntries.IgnoreQueryFilters().Where(e => e.TenantId == tenantId);
        if (query.QuotaType is { } type)
            entries = entries.Where(e => e.QuotaType == type);
        if (query.Feature is { } feature)
            entries = entries.Where(e => e.Feature == feature);
        if (query.EntryType is { } entryType)
            entries = entries.Where(e => e.EntryType == entryType);
        // A day is the tenant's own day: "29 Oct" runs from midnight to midnight where the tenant is, not in UTC.
        var zone = await ZoneOfAsync(tenantId, cancellationToken);
        if (query.From is { } from)
        {
            var start = DayStartUtc(from, zone);
            entries = entries.Where(e => e.OccurredAtUtc >= start);
        }
        if (query.To is { } to)
        {
            var endExclusive = DayStartUtc(to.AddDays(1), zone);
            entries = entries.Where(e => e.OccurredAtUtc < endExclusive);
        }

        var items = await entries
            .ApplySort(query, o => o.OrderByDescending(e => e.OccurredAtUtc).ThenByDescending(e => e.CreatedAt), e => e.Id,
                ("when", e => e.OccurredAtUtc),
                ("feature", e => e.Feature),
                ("what", e => e.EntryType),
                ("units", e => e.UnitsDelta),
                ("balance", e => e.BalanceAfter),
                ("note", e => e.Note))
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(e => new QuotaLedgerEntryDto(
                e.Id, e.QuotaType, e.Feature, e.EntryType, e.UnitsDelta, e.BalanceAfter, e.GrantId, e.ReferenceType, e.ReferenceId, e.Note, e.OccurredAtUtc, null))
            .ToListAsync(cancellationToken);
        var total = await entries.CountForPageAsync(query.Page, query.PageSize, items.Count, cancellationToken);

        if (query.WithConversationText)
            items = await WithCustomerTextAsync(tenantId, items, cancellationToken);

        return new PagedResult<QuotaLedgerEntryDto>(items, total, query.Page, query.PageSize);
    }

    private const int CustomerTextLength = 90;

    /// <summary>An AI reply entry says only "ConversationReply", which does not tell the tenant which conversation it was. This follows the entry to the AI transaction it
    /// paid for, and that to the customer's message it answered, and adds the start of that message. An entry it cannot follow is left as it was.</summary>
    private async Task<List<QuotaLedgerEntryDto>> WithCustomerTextAsync(Guid tenantId, List<QuotaLedgerEntryDto> items, CancellationToken cancellationToken)
    {
        var transactionIds = items
            .Where(i => i.ReferenceType == "AiTransaction" && Guid.TryParse(i.ReferenceId, out _))
            .Select(i => Guid.Parse(i.ReferenceId!))
            .Distinct().ToList();
        if (transactionIds.Count == 0)
            return items;

        // The transaction's own reference is the inbound message the AI answered.
        var messageOf = (await _context.AiTransactions.IgnoreQueryFilters().AsNoTracking()
                .Where(t => t.TenantId == tenantId && transactionIds.Contains(t.Id))
                .Select(t => new { t.Id, t.ReferenceId })
                .ToListAsync(cancellationToken))
            .Where(t => Guid.TryParse(t.ReferenceId, out _))
            .ToDictionary(t => t.Id, t => Guid.Parse(t.ReferenceId!));

        var messageIds = messageOf.Values.Distinct().ToList();
        var textOf = (await _context.Messages.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.TenantId == tenantId && messageIds.Contains(m.Id))
                .Select(m => new { m.Id, m.Text })
                .ToListAsync(cancellationToken))
            .ToDictionary(m => m.Id, m => Snippet(m.Text));

        return items.Select(i =>
            i.ReferenceType == "AiTransaction" && Guid.TryParse(i.ReferenceId, out var tx)
            && messageOf.TryGetValue(tx, out var message) && textOf.TryGetValue(message, out var text) && text is not null
                ? i with { CustomerText = text }
                : i).ToList();
    }

    /// <summary>The first words of a message on one line, cut at a word where it can be.</summary>
    internal static string? Snippet(string? text)
    {
        var flat = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (flat.Length == 0)
            return null;
        if (flat.Length <= CustomerTextLength)
            return flat;

        var cut = flat.LastIndexOf(' ', CustomerTextLength);
        return flat[..(cut > CustomerTextLength / 2 ? cut : CustomerTextLength)] + "…";
    }

    public async Task<PagedResult<TestChatCallDto>> GetTestChatAsync(Guid tenantId, QuotaLedgerQuery query, CancellationToken cancellationToken = default)
    {
        var zone = await ZoneOfAsync(tenantId, cancellationToken);
        var calls = InRange(TestChatReplies(tenantId), query.From, query.To, zone);

        var items = await calls
            .OrderByDescending(e => e.CreatedAt)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(e => new TestChatCallDto(e.Id, e.CreatedAt, e.Model, e.Detail))
            .ToListAsync(cancellationToken);
        var total = await calls.CountForPageAsync(query.Page, query.PageSize, items.Count, cancellationToken);

        return new PagedResult<TestChatCallDto>(items, total, query.Page, query.PageSize);
    }

    /// <summary>The tenant's Test chat replies that the AI gave: calls to the provider marked as tests. A failed attempt is not a reply, and none of it takes credits.</summary>
    private IQueryable<AiExecution> TestChatReplies(Guid tenantId) =>
        _context.AiExecutions.AsNoTracking().IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId && e.Origin == AiCallOrigins.TestChat && e.Task == AiTaskKinds.ConversationReply
                        && e.Mode == AiExecutionMode.Live && e.Status == AiExecutionStatus.Succeeded);

    /// <summary>Narrows to the tenant's own days, as the ledger does: "29 Oct" runs from midnight to midnight where the tenant is.</summary>
    private static IQueryable<AiExecution> InRange(IQueryable<AiExecution> calls, DateOnly? from, DateOnly? to, TimeZoneInfo zone)
    {
        if (from is { } first)
        {
            var start = DayStartUtc(first, zone);
            calls = calls.Where(e => e.CreatedAt >= start);
        }
        if (to is { } last)
        {
            var endExclusive = DayStartUtc(last.AddDays(1), zone);
            calls = calls.Where(e => e.CreatedAt < endExclusive);
        }
        return calls;
    }

    public async Task<QuotaLedgerSummaryDto> GetLedgerSummaryAsync(Guid tenantId, int days, PlatformFeature? feature = null, QuotaEntryType? entryType = null, DateOnly? from = null, DateOnly? to = null, CancellationToken cancellationToken = default)
    {
        days = Math.Clamp(days, 1, 366);

        // Only four columns, summed here: the ledger is one row per movement, and summing a decimal in the database is
        // not something every provider the tests run on can do.
        var rows = await _context.QuotaLedgerEntries.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.TenantId == tenantId)
            .Select(e => new { e.EntryType, e.Feature, e.UnitsDelta, e.OccurredAtUtc })
            .ToListAsync(cancellationToken);

        // The date range narrows everything the screen shows: the totals, the tiles and the graph.
        var zone = await ZoneOfAsync(tenantId, cancellationToken);
        if (from is { } rangeStart)
        {
            var start = DayStartUtc(rangeStart, zone);
            rows = rows.Where(r => r.OccurredAtUtc >= start).ToList();
        }
        if (to is { } rangeEnd)
        {
            var endExclusive = DayStartUtc(rangeEnd.AddDays(1), zone);
            rows = rows.Where(r => r.OccurredAtUtc < endExclusive).ToList();
        }

        static bool IsSpend(QuotaEntryType type) => type is QuotaEntryType.Consumption or QuotaEntryType.ConsumptionReversal;

        var byType = rows.GroupBy(r => r.EntryType)
            .Select(g => new QuotaEntryTotalDto(g.Key, g.Count(), g.Sum(r => r.UnitsDelta)))
            .OrderBy(t => t.EntryType)
            .ToList();

        var byFeature = rows.Where(r => r.Feature is not null && IsSpend(r.EntryType))
            .GroupBy(r => r.Feature!.Value)
            .Select(g => new QuotaFeatureTotalDto(g.Key, g.Count(), -g.Sum(r => r.UnitsDelta)))
            .OrderBy(t => t.Feature)
            .ToList();

        var today = LocalDay(_dateTime.UtcNow, zone);
        var last = to ?? today;
        // With a start date the graph covers exactly the chosen range (at most a year); otherwise the last `days` days.
        var first = from is { } chosen ? (last.DayNumber - chosen.DayNumber >= 366 ? last.AddDays(-365) : chosen) : last.AddDays(-(days - 1));
        if (first > last)
            first = last;
        days = last.DayNumber - first.DayNumber + 1;
        var perDay = rows.Where(r => (feature is null || r.Feature == feature) && (entryType is null || r.EntryType == entryType))
            .Where(r => r.EntryType == QuotaEntryType.Purchase || IsSpend(r.EntryType))
            .GroupBy(r => LocalDay(r.OccurredAtUtc, zone))
            .ToDictionary(g => g.Key, g => (
                Purchased: g.Where(r => r.EntryType == QuotaEntryType.Purchase).Sum(r => r.UnitsDelta),
                Used: -g.Where(r => IsSpend(r.EntryType)).Sum(r => r.UnitsDelta)));

        var daily = Enumerable.Range(0, days)
            .Select(i => first.AddDays(i))
            .Select(d => perDay.TryGetValue(d, out var v) ? new QuotaDailyPointDto(d, v.Purchased, v.Used) : new QuotaDailyPointDto(d, 0m, 0m))
            .ToList();

        var testChat = await InRange(TestChatReplies(tenantId), from, to, zone).CountAsync(cancellationToken);

        return new QuotaLedgerSummaryDto(rows.Count, byType, byFeature, daily, testChat);
    }

    /// <summary>The tenant's own time zone (India Standard Time when it has not chosen one), so history days follow the tenant's clock.</summary>
    private async Task<TimeZoneInfo> ZoneOfAsync(Guid tenantId, CancellationToken cancellationToken) =>
        TimeZoneCatalog.Resolve(await _context.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Id == tenantId).Select(t => t.Timezone).FirstOrDefaultAsync(cancellationToken));

    /// <summary>The UTC moment a local calendar day begins. A day whose midnight does not exist (a daylight-saving jump) begins an hour later.</summary>
    private static DateTime DayStartUtc(DateOnly day, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
            local = local.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    private static DateOnly LocalDay(DateTime utc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));

    /// <summary>The working set for one tenant and quota type: the wallet, every grant not yet written
    /// off (so <see cref="Running"/> starts equal to the ledger's own sum), and the running balance. Opening
    /// it writes off anything already past its expiry, so every later step sees only usable grants.</summary>
    private sealed class Book
    {
        public required QuotaWallet Wallet { get; init; }
        public required List<QuotaGrant> Grants { get; init; }
        public decimal Running { get; set; }
        public int ExpiredCount { get; set; }

        public IEnumerable<QuotaGrant> Live(DateTime now) =>
            Grants.Where(g => g.UnitsRemaining > 0 && g.ExpiresAtUtc > now)
                  .OrderBy(g => g.ExpiresAtUtc).ThenBy(g => g.Origin);
    }

    private async Task<Book> OpenAsync(Guid tenantId, QuotaType type, DateTime now, CancellationToken cancellationToken)
    {
        var wallet = await _context.QuotaWallets.IgnoreQueryFilters()
            .FirstOrDefaultAsync(w => w.TenantId == tenantId && w.QuotaType == type, cancellationToken);
        if (wallet is null)
        {
            wallet = new QuotaWallet { TenantId = tenantId, QuotaType = type };
            _context.QuotaWallets.Add(wallet);
        }

        var grants = await _context.QuotaGrants.IgnoreQueryFilters()
            .Where(g => g.TenantId == tenantId && g.QuotaType == type && g.ExpiredProcessedAtUtc == null)
            .ToListAsync(cancellationToken);

        var book = new Book { Wallet = wallet, Grants = grants, Running = grants.Sum(g => g.UnitsRemaining) };

        foreach (var grant in grants.Where(g => g.ExpiresAtUtc <= now).ToList())
        {
            if (grant.UnitsRemaining > 0)
            {
                var lost = grant.UnitsRemaining;
                grant.UnitsRemaining = 0;
                Post(book, QuotaEntryType.Expiry, -lost, grant.Id, $"expire:{grant.Id}", null, null, null, null, now);
            }

            grant.ExpiredProcessedAtUtc = now;
            book.Grants.Remove(grant);
            book.ExpiredCount++;
        }

        return book;
    }

    /// <summary>Takes <paramref name="units"/> from the live grants, soonest-expiring first (included plan
    /// quota before purchased credits on a tie), one ledger entry per grant touched.</summary>
    private void Draw(Book book, decimal units, QuotaEntryType entryType, string operationKey, string? referenceType, string? referenceId, string? note, Guid? actor, DateTime now, PlatformFeature? feature = null)
    {
        var left = units;
        foreach (var grant in book.Live(now).ToList())
        {
            if (left <= 0)
                break;

            var take = Math.Min(grant.UnitsRemaining, left);
            grant.UnitsRemaining -= take;
            left -= take;
            Post(book, entryType, -take, grant.Id, operationKey, referenceType, referenceId, note, actor, now, feature);
        }
    }

    private void Post(Book book, QuotaEntryType type, decimal delta, Guid? grantId, string operationKey, string? referenceType, string? referenceId, string? note, Guid? actor, DateTime now, PlatformFeature? feature = null)
    {
        book.Running += delta;
        _context.QuotaLedgerEntries.Add(new QuotaLedgerEntry
        {
            TenantId = book.Wallet.TenantId,
            QuotaType = book.Wallet.QuotaType,
            EntryType = type,
            UnitsDelta = delta,
            BalanceAfter = book.Running,
            GrantId = grantId,
            OperationKey = operationKey,
            ReferenceType = referenceType,
            ReferenceId = referenceId,
            Note = note,
            ActorUserId = actor,
            Feature = feature,
            OccurredAtUtc = now
        });
    }

    private static QuotaGrant NewGrant(Guid tenantId, QuotaType type, QuotaGrantOrigin origin, decimal units, DateTime grantedAt, DateTime expiresAt, Guid? paymentId) => new()
    {
        TenantId = tenantId,
        QuotaType = type,
        Origin = origin,
        UnitsGranted = units,
        UnitsRemaining = units,
        GrantedAtUtc = grantedAt,
        ExpiresAtUtc = expiresAt,
        PaymentId = paymentId
    };

    private Task<bool> HasEntryAsync(Guid tenantId, string operationKey, QuotaEntryType type, CancellationToken cancellationToken) =>
        _context.QuotaLedgerEntries.IgnoreQueryFilters()
            .AnyAsync(e => e.TenantId == tenantId && e.OperationKey == operationKey && e.EntryType == type, cancellationToken);

    /// <summary>Runs one operation, and on a lost race (another writer moved the wallet first, or created
    /// it first) throws away what was read and does it again against fresh data.</summary>
    private async Task<T> WithRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (DbUpdateException) when (attempt < MaxAttempts)
            {
                _context.ResetChangeTracker();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }
}
