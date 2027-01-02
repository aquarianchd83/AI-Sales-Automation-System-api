using System.Globalization;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Ai;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Settings;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Application.Platform;

// ----- what the AI Provider Models screen shows ---------------------------------------------------------------------------------------

/// <summary>A model the provider no longer offers, which the refresh removed from the list.</summary>
public record AiModelRefreshRemovedDto(string Provider, string DisplayName, string ModelId);

/// <summary>A model the provider no longer offers that was still chosen somewhere and could not be replaced (no other active model of the same provider and kind), so the refresh kept it. <paramref name="UsedIn"/> says where, in plain words.</summary>
public record AiModelRefreshKeptDto(string Provider, string DisplayName, string ModelId, IReadOnlyList<string> UsedIn, IReadOnlyList<AiModelUseLinkDto>? Links = null, bool IsEmbedding = false);

/// <summary>One screen where a model is chosen: <paramref name="Label"/> is the path in plain words (e.g. "Knowledge Base > Embedding settings > Google embedding model"), <paramref name="Route"/> the app route that opens it.</summary>
public record AiModelUseLinkDto(string Label, string Route);

/// <summary>A retired model that was still chosen somewhere: it was removed and the places that used it now use <paramref name="ReplacedWithModelId"/>. <paramref name="UsedIn"/> says where, in plain words.</summary>
public record AiModelRefreshReplacedDto(string Provider, string DisplayName, string ModelId, string ReplacedWithModelId, IReadOnlyList<string> UsedIn);

/// <summary>Whether a provider could be asked. When <paramref name="Checked"/> is false its models were left exactly as they were, and <paramref name="Message"/> says why.</summary>
public record AiModelRefreshProviderDto(string Provider, bool Checked, string Message);

public record AiModelRefreshResultDto(
    DateTime RanAtUtc,
    IReadOnlyList<AiModelRefreshRemovedDto> Removed,
    IReadOnlyList<AiModelRefreshKeptDto> Kept,
    IReadOnlyList<AiModelRefreshProviderDto> Providers,
    IReadOnlyList<AiModelRefreshReplacedDto> Replaced);

/// <param name="LastSource">"Manual" or "Automatic"; null before the first refresh.</param>
public record AiModelRefreshStatusDto(bool AutoEnabled, int EveryDays, DateTime? LastRefreshedAtUtc, string? LastSource);

public record UpdateAiModelRefreshRequest(bool AutoEnabled, int EveryDays);

/// <summary>Refreshes the AI Provider Models list against what each provider still offers, by hand (the Refresh models button) or on a schedule (the daily job).</summary>
public interface IAiModelRefreshService
{
    Task<AiModelRefreshStatusDto> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<AiModelRefreshStatusDto> UpdateAutoRefreshAsync(UpdateAiModelRefreshRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default);

    /// <summary>Asks each provider in the list which models it still offers and removes the ones it no longer does. A model that is still chosen somewhere is replaced there by the nearest active model of the same provider and kind.</summary>
    Task<AiModelRefreshResultDto> RefreshAsync(Guid actorUserId, string actorEmail, bool automatic, CancellationToken cancellationToken = default);

    /// <summary>What the daily job calls: does nothing while automatic refresh is off or fewer than the chosen days have passed since the last refresh.</summary>
    Task<AiModelRefreshResultDto?> RunScheduledAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// "Deprecated" means the provider's own live model list no longer contains the model. Only Chat and Embedding models are judged (image, voice and
/// video models are not reliably listed), only for a provider whose key works (a provider that cannot be asked is never touched), and a model that
/// is still selected in a setting or under Model by task is removed too, and the setting is moved to the nearest active model of the same provider and kind (same tier such as mini/nano/flash first, then the newest). Only when there is no such model is it kept and reported.
/// </summary>
public class AiModelRefreshService : IAiModelRefreshService
{
    public const string EnabledKey = "AiProviders:ModelRefresh:Enabled";
    public const string EveryDaysKey = "AiProviders:ModelRefresh:EveryDays";
    public const string LastRunKey = "AiProviders:ModelRefresh:LastRunAtUtc";
    public const string LastSourceKey = "AiProviders:ModelRefresh:LastSource";
    public const string RemovedKey = "AiProviders:ModelRefresh:RemovedModels";

    private const int DefaultEveryDays = 7;

    private readonly IApplicationDbContext _context;
    private readonly IAppSettingsStore _store;
    private readonly IProviderModelLister _lister;
    private readonly IPlatformAuditService _audit;
    private readonly IDateTimeProvider _clock;

    public AiModelRefreshService(
        IApplicationDbContext context, IAppSettingsStore store, IProviderModelLister lister, IPlatformAuditService audit, IDateTimeProvider clock)
    {
        _context = context;
        _store = store;
        _lister = lister;
        _audit = audit;
        _clock = clock;
    }

    public async Task<AiModelRefreshStatusDto> GetStatusAsync(CancellationToken cancellationToken = default) =>
        ToStatus(await _store.GetAllAsync(cancellationToken));

    public async Task<AiModelRefreshStatusDto> UpdateAutoRefreshAsync(
        UpdateAiModelRefreshRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default)
    {
        if (request.EveryDays is < 1 or > 90)
            throw new FluentValidation.ValidationException(new[] { new FluentValidation.Results.ValidationFailure(nameof(request.EveryDays), "Choose between 1 and 90 days.") });

        await _store.UpsertAsync(new Dictionary<string, string?>
        {
            [EnabledKey] = request.AutoEnabled ? "true" : "false",
            [EveryDaysKey] = request.EveryDays.ToString(CultureInfo.InvariantCulture),
        }, actorUserId == Guid.Empty ? null : actorUserId, cancellationToken);

        await _audit.LogAsync(actorUserId, actorEmail, PlatformAuditActions.AiProviderModelsRefreshed,
            details: request.AutoEnabled ? $"Automatic refresh on, every {request.EveryDays} days" : "Automatic refresh off", cancellationToken: cancellationToken);

        return await GetStatusAsync(cancellationToken);
    }

    public async Task<AiModelRefreshResultDto?> RunScheduledAsync(CancellationToken cancellationToken = default)
    {
        var status = await GetStatusAsync(cancellationToken);
        if (!status.AutoEnabled)
            return null;

        // The job runs daily; a two-hour grace keeps "every 7 days" from drifting to 8 when a run lands a few minutes early.
        if (status.LastRefreshedAtUtc is { } last && _clock.UtcNow < last.AddDays(status.EveryDays).AddHours(-2))
            return null;

        return await RefreshAsync(Guid.Empty, "system (automatic refresh)", automatic: true, cancellationToken);
    }

    public async Task<AiModelRefreshResultDto> RefreshAsync(Guid actorUserId, string actorEmail, bool automatic, CancellationToken cancellationToken = default)
    {
        var models = await _context.AiProviderModels.ToListAsync(cancellationToken);
        var stored = await _store.GetAllAsync(cancellationToken);
        var inUse = FindModelsInUse(stored);

        var removed = new List<AiModelRefreshRemovedDto>();
        var kept = new List<AiModelRefreshKeptDto>();
        var replaced = new List<AiModelRefreshReplacedDto>();
        var settingChanges = new Dictionary<string, string?>();
        var providers = new List<AiModelRefreshProviderDto>();
        var toRemove = new List<AiProviderModel>();

        foreach (var provider in models.Select(m => m.Provider).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var listed = await _lister.ListAsync(provider, cancellationToken);
            if (!listed.Checked)
            {
                providers.Add(new AiModelRefreshProviderDto(provider, false, listed.Message));
                continue;
            }

            var judged = models
                .Where(m => string.Equals(m.Provider, provider, StringComparison.OrdinalIgnoreCase) && m.ModelType is AiModelType.Chat or AiModelType.Embedding)
                .ToList();
            var gone = judged.Where(m => !IsOffered(listed.ModelIds, m.ModelId)).ToList();

            // Every model of the provider "missing" means the answer itself is wrong (a wrong address, a different kind of list), not that all of them were retired.
            if (judged.Count >= 3 && gone.Count == judged.Count)
            {
                providers.Add(new AiModelRefreshProviderDto(provider, false, $"{provider} answered, but none of our models were in its list, so nothing was removed. Please check the provider's base URL."));
                continue;
            }

            foreach (var model in gone)
            {
                var uses = inUse.TryGetValue((provider.ToLowerInvariant(), model.ModelId.ToLowerInvariant()), out var found) ? found : null;
                if (uses is { Count: > 0 })
                {
                    var goneIds = gone.Select(g => g.Id).ToHashSet();
                    var replacement = PickReplacement(model, judged.Where(m => !goneIds.Contains(m.Id) && m.IsActive && IsOffered(listed.ModelIds, m.ModelId)));
                    if (replacement is null)
                    {
                        kept.Add(new AiModelRefreshKeptDto(model.Provider, model.DisplayName, model.ModelId, uses.Select(u => u.Place).Distinct().ToList(),
                            uses.SelectMany(u => u.Links).DistinctBy(l => l.Route + l.Label).ToList(), model.ModelType == AiModelType.Embedding));
                        continue;
                    }

                    foreach (var use in uses)
                        settingChanges[use.Key] = replacement.ModelId;
                    replaced.Add(new AiModelRefreshReplacedDto(model.Provider, model.DisplayName, model.ModelId, replacement.ModelId, uses.Select(u => u.Place).Distinct().ToList()));
                }

                toRemove.Add(model);
                removed.Add(new AiModelRefreshRemovedDto(model.Provider, model.DisplayName, model.ModelId));
            }

            providers.Add(new AiModelRefreshProviderDto(provider, true, $"{provider} lists {listed.ModelIds.Count} models."));
        }

        if (toRemove.Count > 0)
        {
            _context.AiProviderModels.RemoveRange(toRemove);
            await _context.SaveChangesAsync(cancellationToken);
        }

        var now = _clock.UtcNow;
        var values = new Dictionary<string, string?>(settingChanges)
        {
            [LastRunKey] = now.ToString("o", CultureInfo.InvariantCulture),
            [LastSourceKey] = automatic ? "Automatic" : "Manual",
        };
        if (toRemove.Count > 0)
        {
            // Remembered so the start-up seeding does not add a retired model straight back.
            var lines = ParseRemoved(stored).Concat(toRemove.Select(m => $"{m.Provider}/{m.ModelId}")).Distinct(StringComparer.OrdinalIgnoreCase);
            values[RemovedKey] = string.Join('\n', lines);
        }

        await _store.UpsertAsync(values, actorUserId == Guid.Empty ? null : actorUserId, cancellationToken);

        var details = removed.Count == 0
            ? $"{(automatic ? "Automatic" : "Manual")} refresh: nothing removed"
            : $"{(automatic ? "Automatic" : "Manual")} refresh removed: {string.Join(", ", removed.Select(r => $"{r.Provider}/{r.ModelId}"))}";
        if (kept.Count > 0)
            details += $"; kept (in use, no replacement): {string.Join(", ", kept.Select(k => $"{k.Provider}/{k.ModelId}"))}";
        if (replaced.Count > 0)
            details += $"; moved to a newer model: {string.Join(", ", replaced.Select(r => $"{r.Provider}/{r.ModelId} -> {r.ReplacedWithModelId}"))}";
        await _audit.LogAsync(actorUserId, actorEmail, PlatformAuditActions.AiProviderModelsRefreshed, details: details, cancellationToken: cancellationToken);

        return new AiModelRefreshResultDto(now, removed, kept, providers, replaced);
    }

    private static AiModelRefreshStatusDto ToStatus(IReadOnlyDictionary<string, string?> stored)
    {
        string? Get(string key) => stored.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

        var enabled = !string.Equals(Get(EnabledKey), "false", StringComparison.OrdinalIgnoreCase);
        var days = int.TryParse(Get(EveryDaysKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d is >= 1 and <= 90 ? d : DefaultEveryDays;
        DateTime? last = DateTime.TryParse(Get(LastRunKey), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? DateTime.SpecifyKind(t, DateTimeKind.Utc)
            : null;
        return new AiModelRefreshStatusDto(enabled, days, last, Get(LastSourceKey));
    }

    /// <summary>The seeder's view of what a refresh has already removed: "provider/model id" lines, any case.</summary>
    public static IReadOnlySet<string> ParseRemoved(string? raw) =>
        (raw ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Offered means the provider lists the id itself, or a dated version of it (an alias such as "claude-sonnet-5" is listed as "claude-sonnet-5-2026…").</summary>
    public static bool IsOffered(IReadOnlySet<string> listed, string modelId)
    {
        var id = modelId.Trim();
        if (listed.Contains(id))
            return true;
        return listed.Any(l => l.StartsWith(id + "-", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> ParseRemoved(IReadOnlyDictionary<string, string?> stored) =>
        stored.TryGetValue(RemovedKey, out var raw) ? ParseRemoved(raw) : Array.Empty<string>();

    private record ModelUse(string Key, string Place, IReadOnlyList<AiModelUseLinkDto> Links);

    private static readonly string[] Tiers = { "nano", "mini", "flash-lite", "flash", "lite", "haiku", "sonnet", "opus", "pro" };

    private static string? TierOf(string modelId) => Tiers.FirstOrDefault(t => ("-" + modelId.Replace('.', '-').Replace('_', '-') + "-").Contains("-" + t + "-", StringComparison.OrdinalIgnoreCase));

    /// <summary>The nearest of the remaining models: the same tier (mini, nano, flash...) first, then the longest shared start of the id, then the newest id.</summary>
    private static AiProviderModel? PickReplacement(AiProviderModel old, IEnumerable<AiProviderModel> candidates)
    {
        var tier = TierOf(old.ModelId);
        return candidates
            .Where(c => c.ModelType == old.ModelType)
            .OrderByDescending(c => tier is not null && string.Equals(TierOf(c.ModelId), tier, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => SharedPrefix(old.ModelId, c.ModelId))
            .ThenByDescending(c => c.ModelId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static int SharedPrefix(string a, string b)
    {
        var n = 0;
        while (n < a.Length && n < b.Length && char.ToLowerInvariant(a[n]) == char.ToLowerInvariant(b[n]))
            n++;
        return n;
    }

    /// <summary>The screens where this setting can be changed, in plain words. The embedding model is also on the Knowledge Base page (Embedding settings).</summary>
    private static IReadOnlyList<AiModelUseLinkDto> LinksFor(string provider, string settingKey, string place)
    {
        var links = new List<AiModelUseLinkDto>();
        if (settingKey.EndsWith(":EmbeddingModel", StringComparison.Ordinal))
            links.Add(new AiModelUseLinkDto($"Knowledge Base > Embedding settings > \"{provider} embedding model\"", "/platform/knowledge"));
        if (settingKey.StartsWith("AiProviders:", StringComparison.Ordinal))
        {
            var label = settingKey.StartsWith("AiProviders:TaskModels:", StringComparison.Ordinal)
                ? $"Configuration > AI Providers > Model by task ({place.Replace("Model by task (", string.Empty).TrimEnd(')')})"
                : $"Configuration > AI Providers > \"{provider} {(settingKey.EndsWith(":EmbeddingModel", StringComparison.Ordinal) ? "Embedding Model" : "Chat Model")}\"";
            links.Add(new AiModelUseLinkDto(label, "/settings/ai-providers"));
        }
        return links;
    }

    /// <summary>Every (provider, model) that a setting points at right now, with the setting key and a plain-words place for each: the settings that name a catalogue model, and Model by task.</summary>
    private static Dictionary<(string Provider, string Model), List<ModelUse>> FindModelsInUse(IReadOnlyDictionary<string, string?> stored)
    {
        var result = new Dictionary<(string, string), List<ModelUse>>();

        void Add(string provider, string? model, string place, string settingKey)
        {
            if (string.IsNullOrWhiteSpace(model))
                return;
            var key = (provider.ToLowerInvariant(), model.Trim().ToLowerInvariant());
            if (!result.TryGetValue(key, out var places))
                result[key] = places = new List<ModelUse>();
            if (!places.Any(p => p.Key == settingKey))
                places.Add(new ModelUse(settingKey, place, LinksFor(provider, settingKey, place)));
        }

        string Value(AppSettingDefinition d) => stored.TryGetValue(d.Key, out var v) && !string.IsNullOrWhiteSpace(v) ? v! : d.DefaultValue ?? string.Empty;

        foreach (var d in AppSettingCatalog.All)
        {
            if (d.ModelFrom is { } source)
                Add(source.Provider, Value(d), d.Category == "AiProviders" ? "the AI Providers settings" : $"the {d.Category} settings", d.Key);
        }

        foreach (var group in AiModelGroups.All)
        {
            foreach (var provider in AiFeatures.Providers)
            {
                var key = AiModelGroups.SettingKey(group.Key, provider);
                var definition = AppSettingCatalog.All.FirstOrDefault(d => d.Key == key);
                var value = stored.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : definition?.DefaultValue;
                Add(provider, value, $"Model by task ({group.Title})", key);
            }
        }

        return result;
    }
}
