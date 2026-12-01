using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Serilog.Core;
using Serilog.Events;
using WhatsAppSalesAutomation.Application.Common;
using WhatsAppSalesAutomation.Application.ErrorLogs;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Api.Logging;

/// <summary>
/// Serilog sink that copies every Error/Fatal event into the Error Logs table (via <see cref="ErrorLogQueue"/>), so the platform admin can
/// look an error up by the Error ID the user saw. Never throws and never blocks: a problem here must not cause another error.
/// </summary>
public class ErrorLogSink : ILogEventSink
{
    public const string ErrorIdProperty = "ErrorId";

    private readonly ErrorLogQueue _queue;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ErrorLogSink(ErrorLogQueue queue, IHttpContextAccessor httpContextAccessor)
    {
        _queue = queue;
        _httpContextAccessor = httpContextAccessor;
    }

    public void Emit(LogEvent logEvent)
    {
        try
        {
            if (logEvent.Level < LogEventLevel.Error)
                return;

            var source = Text(logEvent, "SourceContext");
            // Saving an error row can itself fail (database down) and EF logs that at Error level - writing it down again would loop forever.
            if (source is not null && (source.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) || source.Contains(nameof(ErrorLogWriterService), StringComparison.Ordinal)))
                return;

            var request = _httpContextAccessor.HttpContext?.Request;
            var message = logEvent.RenderMessage();
            // For an exception the useful place is where it was thrown, not the middleware or job runner that caught and logged it.
            var (throwModule, throwMethod) = logEvent.Exception is null ? (null, null) : ThrowSite(logEvent.Exception);

            var entry = new ErrorLogEntry
            {
                ErrorCode = Text(logEvent, ErrorIdProperty) ?? ErrorCodeGenerator.New(),
                OccurredAtUtc = logEvent.Timestamp.UtcDateTime,
                Level = logEvent.Level == LogEventLevel.Fatal ? "Fatal" : "Error",
                TenantId = Guid.TryParse(Text(logEvent, TenantLogScope.PropertyName), out var tenantId) ? tenantId : null,
                Module = Truncate(throwModule ?? Text(logEvent, "Namespace") ?? source, 300),
                Method = Truncate(throwMethod ?? Text(logEvent, "Method"), 200),
                Message = Truncate(ErrorLogMasker.Mask(message), 2000) ?? string.Empty,
                Exception = ErrorLogMasker.Mask(logEvent.Exception?.ToString()),
                RequestMethod = Truncate(request?.Method, 10),
                RequestPath = Truncate(request?.Path.Value, 500)
            };

            _queue.TryEnqueue(entry);
        }
        catch
        {
            // Swallow: logging must never break the caller.
        }
    }

    /// <summary>The first frame of our own code in the innermost exception's stack: the class and method that actually failed.</summary>
    private static (string? Module, string? Method) ThrowSite(Exception exception)
    {
        var inner = exception;
        while (inner.InnerException is not null)
            inner = inner.InnerException;

        foreach (var frame in new StackTrace(inner, false).GetFrames() ?? Array.Empty<StackFrame>())
        {
            var method = frame.GetMethod();
            var type = method?.DeclaringType;
            if (method is null || type?.FullName is null || !type.FullName.StartsWith("WhatsAppSalesAutomation.", StringComparison.Ordinal))
                continue;

            var owner = type;
            var name = method.Name;
            // async methods and lambdas live in compiler-made nested types named like "<SendStep>d__12": report the real class and method.
            if (type.IsNested && type.Name.StartsWith('<'))
            {
                owner = type.DeclaringType ?? type;
                var match = Regex.Match(type.Name, "^<(?<m>[^>]+)>");
                if (match.Success)
                    name = match.Groups["m"].Value;
            }

            return (owner.FullName, name);
        }

        return (null, null);
    }

    private static string? Text(LogEvent logEvent, string property) =>
        logEvent.Properties.TryGetValue(property, out var value)
            ? (value is ScalarValue { Value: { } scalar } ? scalar.ToString() : value.ToString().Trim('"'))
            : null;

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max];
}
