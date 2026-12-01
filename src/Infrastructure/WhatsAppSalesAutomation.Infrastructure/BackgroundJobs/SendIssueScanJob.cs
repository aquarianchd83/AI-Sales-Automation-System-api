using Hangfire;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.SendIssues;

namespace WhatsAppSalesAutomation.Infrastructure.BackgroundJobs;

/// <summary>Platform-wide check for messages that are stuck without any error being raised - see <see cref="SendIssueScanner"/>.</summary>
public class SendIssueScanJob
{
    private readonly ISendIssueScanner _scanner;
    private readonly ILogger<SendIssueScanJob> _logger;

    public SendIssueScanJob(ISendIssueScanner scanner, ILogger<SendIssueScanJob> logger)
    {
        _scanner = scanner;
        _logger = logger;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 60)]
    public async Task RunAsync()
    {
        var result = await _scanner.ScanAsync();
        _logger.LogInformation("Send issue scan: {Reported} seen, {Resolved} resolved", result.Reported, result.Resolved);
    }
}
