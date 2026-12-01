using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.ErrorLogs;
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

    public ErrorLogWriterService(ErrorLogQueue queue, IServiceScopeFactory scopeFactory, IConfiguration configuration)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _configuration = configuration;
    }

    // The purge has its own timer: it must run even when no error arrives for days, or old rows (stack traces included) would linger.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(WriteLoopAsync(stoppingToken), PurgeLoopAsync(stoppingToken));

    private async Task WriteLoopAsync(CancellationToken stoppingToken)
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
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private async Task PurgeLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            // A minute after start, so the purge never competes with start-up, then once a day.
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            using var timer = new PeriodicTimer(PurgeEvery);
            do
            {
                await PurgeAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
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

            // The Error ID is the table's unique key. A code that is already taken (rare, but it grows likelier as rows pile up) gets a fresh
            // one, so one clash can never make the whole batch fail and lose the other errors.
            var codes = batch.Select(e => e.ErrorCode).ToList();
            var used = (await db.ErrorLogEntries.AsNoTracking().Where(e => codes.Contains(e.ErrorCode)).Select(e => e.ErrorCode).ToListAsync(cancellationToken))
                .ToHashSet();
            foreach (var entry in batch)
            {
                while (!used.Add(entry.ErrorCode))
                    entry.ErrorCode = ErrorCodeGenerator.New();
                db.ErrorLogEntries.Add(entry);
            }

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

    private async Task PurgeAsync(CancellationToken cancellationToken)
    {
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
