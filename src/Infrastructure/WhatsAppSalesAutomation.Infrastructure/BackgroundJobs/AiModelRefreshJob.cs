using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Platform;

namespace WhatsAppSalesAutomation.Infrastructure.BackgroundJobs;

/// <summary>Daily: refreshes the AI Provider Models list when automatic refresh is on and the chosen number of days has passed. Never throws.</summary>
public class AiModelRefreshJob
{
    private readonly IAiModelRefreshService _refresh;
    private readonly ILogger<AiModelRefreshJob> _logger;

    public AiModelRefreshJob(IAiModelRefreshService refresh, ILogger<AiModelRefreshJob> logger)
    {
        _refresh = refresh;
        _logger = logger;
    }

    public async Task RunAsync()
    {
        try
        {
            var result = await _refresh.RunScheduledAsync();
            if (result is not null)
                _logger.LogInformation("AI model refresh removed {Removed} models, kept {Kept} in use", result.Removed.Count, result.Kept.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI model refresh failed");
        }
    }
}
