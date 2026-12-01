using WhatsAppSalesAutomation.Domain.Enums;

namespace WhatsAppSalesAutomation.Application.SendIssues;

/// <summary>Why a customer whose message already exists has not moved on. <see cref="Code"/> is null when nothing is wrong (yet).</summary>
public record SendDiagnosis(string? Code, string Reason, string Fix)
{
    public string ForTenant => Fix.Length == 0 ? Reason : $"{Reason} {Fix}";
}

/// <summary>
/// A message row reserves its step, so a later run skips the customer. This says what that row actually means - still being sent, failed and
/// waiting, failed for good, or cut off - instead of one "on its way" for all of them. Pure so it can be tested.
/// </summary>
public static class ExistingMessageDiagnosis
{
    /// <summary>The age at which a Queued row is stuck rather than being sent; the retry job's own threshold.</summary>
    public static readonly TimeSpan StaleQueued = TimeSpan.FromMinutes(10);

    public static SendDiagnosis Diagnose(
        MessageStatus status, int attemptCount, DateTime? nextAttemptAt, DateTime createdAt, string? failureReason,
        int maxAttempts, bool retryJobEnabled, DateTime now)
    {
        var why = string.IsNullOrWhiteSpace(failureReason) ? "no reason given" : failureReason.Trim().TrimEnd('.');
        const string switchOn = "Switch on \"Campaign send retries\" in background jobs, or use Retry on the message in the customer's history.";

        switch (status)
        {
            case MessageStatus.Queued when createdAt > now - StaleQueued:
                return new SendDiagnosis(null, "This message is already on its way.", "Please wait a minute and refresh.");

            case MessageStatus.Queued:
                return retryJobEnabled
                    ? new SendDiagnosis(SendIssueCodes.StuckInQueue, "The message was prepared but WhatsApp never confirmed it.",
                        "The retry job sends it again; check the customer's chat if it stays here.")
                    : new SendDiagnosis(SendIssueCodes.RetryJobOff,
                        "The message was prepared but WhatsApp never confirmed it, and automatic retry is switched off.",
                        "Check the customer's chat first, then switch on \"Campaign send retries\" in background jobs.");

            case MessageStatus.Failed when attemptCount >= maxAttempts:
                return new SendDiagnosis(SendIssueCodes.GivenUp, $"The message failed and is no longer retried: {why}.",
                    "Fix the cause, then use Retry on the message in the customer's history.");

            case MessageStatus.Failed when !retryJobEnabled:
                return new SendDiagnosis(SendIssueCodes.RetryJobOff,
                    $"The last attempt failed: {why}. Automatic retry is switched off, so it will not be tried again.", switchOn);

            case MessageStatus.Failed:
                var when = nextAttemptAt is { } at && at > now
                    ? $"It is tried again after {at:dd MMM HH:mm} UTC."
                    : "It is tried again at the next retry run.";
                return new SendDiagnosis(SendIssueCodes.WaitingForRetry, $"The last attempt failed: {why}.",
                    $"{when} If the same error repeats, fix the cause (for example the WhatsApp connection).");

            default:
                return new SendDiagnosis(null, "This message has already been sent.", "Refresh to see its status.");
        }
    }
}
