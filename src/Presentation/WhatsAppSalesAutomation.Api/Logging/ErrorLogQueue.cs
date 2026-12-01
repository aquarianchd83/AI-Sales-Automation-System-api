using System.Threading.Channels;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Api.Logging;

/// <summary>
/// Hand-off between <see cref="ErrorLogSink"/> (called on whatever thread logged the error, must never block or throw) and
/// <see cref="ErrorLogWriterService"/> (saves the rows to the database in the background). Bounded, and drops the newest entry when full -
/// an error storm must never take the app down or fill its memory.
/// </summary>
public class ErrorLogQueue
{
    private readonly Channel<ErrorLogEntry> _channel = Channel.CreateBounded<ErrorLogEntry>(
        new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public bool TryEnqueue(ErrorLogEntry entry) => _channel.Writer.TryWrite(entry);

    public ChannelReader<ErrorLogEntry> Reader => _channel.Reader;
}
