using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.Credits;

/// <summary>
/// Process-wide copy of the credit price list (CreditScenarioSettings: what each scenario costs), which every AI reply, send and
/// knowledge action reads. Platform-wide (no tenant), so one entry serves everyone.
///
/// Kept correct like <see cref="FeatureAccessCache"/>: <c>FeatureAccessInvalidationInterceptor</c> drops it once a save that touched a
/// CreditScenarioSetting row commits, whichever code path made it. <see cref="Lifetime"/> only covers an edit this process never saw
/// (another API instance, a hand-run SQL fix). The generation stops a read that started before an edit from storing the old prices.
/// </summary>
public sealed class CreditPriceCache
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private readonly Func<DateTime> _clock;
    private long _generation;
    private Entry? _entry;

    private sealed record Entry(IReadOnlyDictionary<CreditScenario, decimal> Prices, DateTime ExpiresAtUtc);

    public CreditPriceCache() : this(() => DateTime.UtcNow) { }

    public CreditPriceCache(Func<DateTime> clock) => _clock = clock;

    public long Generation => Interlocked.Read(ref _generation);

    public bool TryGet(out IReadOnlyDictionary<CreditScenario, decimal> prices)
    {
        var entry = Volatile.Read(ref _entry);
        if (entry is not null && entry.ExpiresAtUtc > _clock())
        {
            prices = entry.Prices;
            return true;
        }

        prices = null!;
        return false;
    }

    public void Set(IReadOnlyDictionary<CreditScenario, decimal> prices, long generationBeforeRead)
    {
        if (Generation != generationBeforeRead)
            return;

        Volatile.Write(ref _entry, new Entry(prices, _clock() + Lifetime));

        // An invalidation that landed between the check above and this write must still win.
        if (Generation != generationBeforeRead)
            Volatile.Write(ref _entry, null);
    }

    public void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _entry, null);
    }
}
