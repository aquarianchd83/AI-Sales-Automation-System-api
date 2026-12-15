using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Settings;

namespace WhatsAppSalesAutomation.Infrastructure.BackgroundJobs;

/// <summary>Daily: if any saved secret can no longer be read, alert the platform operators (in-app + email, once a day). Read-only; never throws.</summary>
public class SecretHealthJob
{
    private readonly ISecretHealthService _health;
    private readonly ILogger<SecretHealthJob> _logger;

    public SecretHealthJob(ISecretHealthService health, ILogger<SecretHealthJob> logger)
    {
        _health = health;
        _logger = logger;
    }

    public async Task RunAsync()
    {
        try
        {
            await _health.CheckAndNotifyAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saved-secret check failed");
        }
    }
}
