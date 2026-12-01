using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Api.Logging;

/// <summary>
/// Background writer for <see cref="ErrorLogQueue"/>: saves queued errors to the ErrorLogEntries table in small batches, and once a day
/// removes rows older than "ErrorLogs:RetentionDays" (default 30, never less than 7). Failures here are swallowed on purpose - see
/// <see cref="ErrorLogSink"/>.
/// </summary>
public class ErrorLogWriterService : BackgroundService
{
    private const int MaxBatch = 50;
    private static readonly TimeSpan PurgeEvery = TimeSpan.FromHours(24);

    private readonly ErrorLogQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private DateTime _lastPurgeUtc = DateTime.MinValue;

    public ErrorLogWriterService(ErrorLogQueue queue, IServiceScopeFactory scopeFactory, IConfiguration configuration)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<ErrorLogEntry>(MaxBatch);
        try
        {
            while (await _queue.Reader.WaitToReadAsync(stoppingToken))
            {
                batch.Clear();
                while (batch.Count < MaxBatch && _queue.Reader.TryRead(out var entry))
                    batch.Add(entry);

                await SaveAsync(batch, stoppingToken);
                await PurgeIfDueAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private async Task SaveAsync(List<ErrorLogEntry> batch, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            foreach (var entry in batch)
                db.ErrorLogEntries.Add(entry);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not logged through ILogger (that would come straight back here); the console is enough.
            Console.Error.WriteLine($"Could not save {batch.Count} error log row(s): {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task PurgeIfDueAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _lastPurgeUtc < PurgeEvery)
            return;

        _lastPurgeUtc = DateTime.UtcNow;
        try
        {
            var days = Math.Max(_configuration.GetValue("ErrorLogs:RetentionDays", 30), 7);
            var cutoff = DateTime.UtcNow.AddDays(-days);
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            await db.ErrorLogEntries.Where(e => e.OccurredAtUtc < cutoff).ExecuteDeleteAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not purge old error log rows: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
