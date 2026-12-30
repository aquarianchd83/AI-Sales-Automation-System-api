using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;

namespace WhatsAppSalesAutomation.Infrastructure.WhatsApp;

/// <summary>Stamps the time of Meta's last webhook call. Written at most once every few minutes (each write reloads the live settings), and never allowed to
/// break the webhook itself.</summary>
public class WebhookActivityRecorder : IWebhookActivityRecorder
{
    private static readonly TimeSpan MinGap = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, DateTime> LastWrite = new();

    private readonly IAppSettingsStore _store;
    private readonly IDateTimeProvider _clock;
    private readonly ILogger<WebhookActivityRecorder> _logger;

    public WebhookActivityRecorder(IAppSettingsStore store, IDateTimeProvider clock, ILogger<WebhookActivityRecorder> logger)
    {
        _store = store;
        _clock = clock;
        _logger = logger;
    }

    public async Task RecordAsync(bool handshake, CancellationToken cancellationToken = default)
    {
        var key = handshake ? MetaSetupChecklistKeys.LastWebhookVerifiedAt : MetaSetupChecklistKeys.LastWebhookAt;
        var now = _clock.UtcNow;
        if (LastWrite.TryGetValue(key, out var last) && now - last < MinGap)
            return;
        LastWrite[key] = now;
        try
        {
            await _store.UpsertAsync(new Dictionary<string, string?> { [key] = now.ToString("O") }, null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record the time of the last WhatsApp webhook call");
        }
    }
}
