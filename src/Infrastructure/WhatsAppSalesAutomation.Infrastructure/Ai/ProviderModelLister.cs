using System.Text.Json;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;

namespace WhatsAppSalesAutomation.Infrastructure.Ai;

/// <summary>
/// Reads each provider's model list (the same free, read-only call the key check uses, followed through all its pages). Keys travel in headers,
/// never the URL, and this client's loggers are removed (see DependencyInjection), so a key is never written to a log.
/// </summary>
public class ProviderModelLister : IProviderModelLister
{
    private const int MaxPages = 20;

    private readonly HttpClient _httpClient;
    private readonly IPlatformAiConfigProvider _configProvider;
    private readonly ILogger<ProviderModelLister> _logger;

    public ProviderModelLister(HttpClient httpClient, IPlatformAiConfigProvider configProvider, ILogger<ProviderModelLister> logger)
    {
        _httpClient = httpClient;
        _configProvider = configProvider;
        _logger = logger;
        _httpClient.Timeout = TimeSpan.FromSeconds(20);
    }

    public async Task<ProviderModelListDto> ListAsync(string provider, CancellationToken cancellationToken)
    {
        var c = _configProvider.Get();
        var name = provider.Trim();

        string? apiKey;
        switch (name.ToLowerInvariant())
        {
            case "anthropic":
                apiKey = c.AnthropicApiKey;
                name = "Anthropic";
                break;
            case "openai":
                apiKey = c.OpenAiApiKey;
                name = "OpenAI";
                break;
            case "google":
                apiKey = c.GoogleApiKey;
                name = "Google";
                break;
            default:
                return Unchecked(provider, $"{provider} has no live model list we can read, so its models were left as they are.");
        }

        if (!c.IsEnabled(name))
            return Unchecked(name, $"{name} is switched off in AI Providers, so its models were left as they are.");
        if (string.IsNullOrWhiteSpace(apiKey))
            return Unchecked(name, $"No API key is saved for {name}, so its models were left as they are.");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string? cursor = null;
            for (var page = 0; page < MaxPages; page++)
            {
                using var request = Build(c, name, apiKey, cursor);
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    var status = (int)response.StatusCode;
                    var why = status is 401 or 403 or 400 ? $"{name} rejected the API key (HTTP {status})." : $"{name} answered HTTP {status}.";
                    return Unchecked(name, $"{why} Its models were left as they are.");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                cursor = Collect(name, doc.RootElement, ids);
                if (cursor is null)
                    break;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning("Model list for {Provider} could not be read: {Reason}", name, ex.GetType().Name);
            return Unchecked(name, $"Could not reach {name}. Its models were left as they are.");
        }

        return ids.Count == 0
            ? Unchecked(name, $"{name} returned an empty list, so its models were left as they are.")
            : new ProviderModelListDto(name, true, $"{name} lists {ids.Count} models.", ids);
    }

    private static HttpRequestMessage Build(AiCredentials c, string provider, string key, string? cursor)
    {
        switch (provider)
        {
            case "Anthropic":
            {
                var path = "models?limit=1000" + (cursor is null ? string.Empty : "&after_id=" + Uri.EscapeDataString(cursor));
                var request = new HttpRequestMessage(HttpMethod.Get, Url(c.AnthropicBaseUrl, path));
                request.Headers.Add("x-api-key", key);
                request.Headers.Add("anthropic-version", c.AnthropicApiVersion);
                return request;
            }
            case "OpenAI":
            {
                var request = new HttpRequestMessage(HttpMethod.Get, Url(c.OpenAiBaseUrl, "models"));
                request.Headers.Add("Authorization", $"Bearer {key}");
                return request;
            }
            default:
            {
                var path = "models?pageSize=1000" + (cursor is null ? string.Empty : "&pageToken=" + Uri.EscapeDataString(cursor));
                var request = new HttpRequestMessage(HttpMethod.Get, Url(c.GoogleBaseUrl, path));
                request.Headers.Add("x-goog-api-key", key);
                return request;
            }
        }
    }

    /// <summary>Adds this page's model ids and returns the cursor of the next page, or null when it was the last.</summary>
    private static string? Collect(string provider, JsonElement root, HashSet<string> ids)
    {
        if (provider == "Google")
        {
            if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in models.EnumerateArray())
                {
                    if (m.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } s)
                        ids.Add(s.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? s["models/".Length..] : s);
                }
            }

            return root.TryGetProperty("nextPageToken", out var next) && next.GetString() is { Length: > 0 } token ? token : null;
        }

        string? last = null;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in data.EnumerateArray())
            {
                if (m.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } s)
                {
                    ids.Add(s);
                    last = s;
                }
            }
        }

        var more = provider == "Anthropic" && root.TryGetProperty("has_more", out var hm) && hm.ValueKind == JsonValueKind.True;
        return more ? last : null;
    }

    private static ProviderModelListDto Unchecked(string provider, string message) =>
        new(provider, false, message, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private static Uri Url(string baseUrl, string path) => new(baseUrl.EndsWith('/') ? baseUrl + path : baseUrl + "/" + path);
}
