using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace WhatsAppSalesAutomation.Api.Caching;

/// <summary>
/// Short-lived, in-process memo for expensive read-only aggregates (reports, the platform dashboard): the same question asked again within
/// <c>lifetime</c> gets the stored answer instead of re-running a dozen aggregate queries. Nothing invalidates these entries, so this is only
/// for numbers where "up to a minute or two old" is fine; anything that must be exact after an edit does not belong here.
///
/// The key is the area, the tenant (or "platform" for the platform admin's cross-tenant views) and every argument of the question, so two
/// tenants, or two date ranges, never share an entry.
/// </summary>
public sealed class ReadModelCache
{
    private readonly IMemoryCache _cache;

    public ReadModelCache(IMemoryCache cache) => _cache = cache;

    public static string Key(string area, Guid? tenantId, object? args) =>
        $"read-model:{area}:{(tenantId is { } id ? id.ToString("N") : "platform")}:{(args is null ? "" : JsonSerializer.Serialize(args))}";

    /// <param name="refresh">True skips the stored answer and stores the fresh one - a screen's Refresh button.</param>
    public async Task<T> GetOrLoadAsync<T>(string area, Guid? tenantId, object? args, TimeSpan lifetime, bool refresh, Func<Task<T>> load)
    {
        var key = Key(area, tenantId, args);
        if (!refresh && _cache.TryGetValue(key, out T? cached) && cached is not null)
            return cached;

        var value = await load();
        _cache.Set(key, value, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = lifetime, Size = 1 });
        return value;
    }
}
