namespace WhatsAppSalesAutomation.Application.Messaging;

/// <summary>
/// The three moving parts of the campaign send pipeline. Each is called by a thin Hangfire job
/// wrapper in Infrastructure on its own recurring schedule; the business logic lives entirely here
/// so it is testable and runnable on demand independent of Hangfire (see the ops endpoint), either
/// across every eligible campaign or scoped to one via <paramref name="campaignId"/>&#160;- see the
/// per-campaign run-jobs endpoint.
/// </summary>
public interface ICampaignSendService
{
    /// <summary>Promotes due Scheduled campaigns to Running, then sends the Initial step to Pending
    /// campaign customers. <paramref name="campaignId"/> null runs across every eligible campaign;
    /// given, scopes both the promotion and the sends to that one campaign.</summary>
    Task<SendRunResult> ProcessInitialSendsAsync(Guid? campaignId = null, CancellationToken cancellationToken = default);

    /// <summary>Sends the next due follow-up to customers awaiting one. <paramref name="campaignId"/>
    /// null runs across every eligible campaign; given, scopes to that one campaign's customers.</summary>
    Task<SendRunResult> ProcessFollowUpsAsync(Guid? campaignId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends the campaign's first message to one audience member right now - used when their consent has just been recorded, so the
    /// message goes out while the customer is in conversation with the business. Every rule of a normal send still applies (campaign
    /// running, consent gate, volume limits, quota), and the per-step idempotency key means it can never go out twice: a member who is
    /// not Pending or WaitingForContent is reported AlreadyProcessed and nothing is sent. When the message content is not ready the member
    /// becomes WaitingForContent and the scheduled send picks them up once it is.
    /// </summary>
    Task<FirstMessageOutcome> SendFirstMessageAsync(Guid campaignCustomerId, CancellationToken cancellationToken = default);

    /// <summary>Retries Failed sends within their attempt budget, and reconciles sends stuck at Queued
    /// past a staleness threshold (see the class remarks on the residual double-send risk this
    /// carries). <paramref name="campaignId"/> null runs across every eligible message; given, scopes
    /// to messages that belong to that one campaign's customers.</summary>
    Task<SendRunResult> RetryFailedSendsAsync(Guid? campaignId = null, CancellationToken cancellationToken = default);

    /// <summary>Manually retries one Failed message belonging to <paramref name="campaignId"/>,
    /// regardless of how many attempts it already used up - unlike <see cref="RetryFailedSendsAsync"/>,
    /// this ignores the attempt-budget gate since the caller is asking for this specific message by
    /// id. Still requires the owning campaign to be Running, same as a scheduled retry. Throws
    /// <c>NotFoundException</c> if the message doesn't exist or isn't this campaign's, and
    /// <c>ConflictException</c> if it isn't currently Failed.</summary>
    Task<CampaignMessageRetryResultDto> RetryMessageAsync(Guid campaignId, Guid messageId, CancellationToken cancellationToken = default);

    /// <summary>Resends every Failed message of one step of <paramref name="campaignId"/> in one go -
    /// the bulk form of <see cref="RetryMessageAsync"/>, same attempt-budget bypass. The campaign must be
    /// Running (throws <c>ConflictException</c> otherwise, rather than letting each retry be abandoned).</summary>
    Task<SendRunResult> ResendFailedForStepAsync(Guid campaignId, int stepNumber, CancellationToken cancellationToken = default);

    /// <summary>Sends the next step now to customers of <paramref name="campaignId"/> who are Pending (their
    /// Initial step) or awaiting a follow-up, without waiting for the follow-up delay to elapse. Limited to
    /// <paramref name="customerIds"/> when given, otherwise everyone eligible. Goes through the same checks as
    /// a scheduled send (opt-in, approved template, prepaid quota), so a customer who cannot be sent to is
    /// counted as skipped rather than failing the call. The campaign must be Running (throws
    /// <c>ConflictException</c> otherwise); at most one send run's worth of customers is processed.</summary>
    Task<SendRunResult> ForceNextStepAsync(Guid campaignId, IReadOnlyCollection<Guid>? customerIds, CancellationToken cancellationToken = default);

    /// <summary>Sends the message a customer last received in <paramref name="campaignId"/> once more, right now, for a
    /// customer who says they did not get it. It goes through the same checks as a normal send (opt-in, consent, approved
    /// template, limits, prepaid quota) but never moves the customer in the pipeline: their step, status and follow-up
    /// schedule stay exactly as they were. The campaign must be Running (<c>ConflictException</c> otherwise), and the
    /// customer must already have been messaged.</summary>
    Task<SendRunResult> ResendLastMessageAsync(Guid campaignId, Guid customerId, CancellationToken cancellationToken = default);

    /// <summary>Closes every Running campaign that is done - no audience member still Pending or
    /// awaiting a follow-up, or the campaign's expected end date has passed - by marking it Completed.
    /// Driven by its own twice-daily job, not by the send jobs. Returns which were closed and which stay running, by name.</summary>
    Task<CampaignCompletionResult> CompleteFinishedCampaignsAsync(Guid? campaignId = null, CancellationToken cancellationToken = default);
}

/// <summary>What one completion run did, by campaign name, so the tenant's "finished running" notice can say which.</summary>
public record CampaignCompletionResult(IReadOnlyList<string> Completed, IReadOnlyList<string> StillRunning);

public record SendRunResult(int Considered, int Sent, int Failed, int Skipped)
{
    public static readonly SendRunResult Empty = new(0, 0, 0, 0);

    /// <summary>Why a customer was skipped or failed, one plain-language line each (what happened and what to do),
    /// written for a non-technical tenant. Filled by the force-next-step path so its toast can explain itself;
    /// the scheduled jobs leave it empty.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();

    public static SendRunResult SkippedBecause(string reason) => Empty with { Considered = 1, Skipped = 1, Reasons = new[] { reason } };
}

/// <summary>What <see cref="ICampaignSendService.SendFirstMessageAsync"/> did. <paramref name="Status"/> is one of <see cref="FirstMessageStatus"/>.</summary>
public record FirstMessageOutcome(string Status, string? Detail = null);

public static class FirstMessageStatus
{
    /// <summary>The message went out.</summary>
    public const string Sent = "Sent";

    /// <summary>The provider rejected it; the retry job tries again within its attempt budget.</summary>
    public const string Failed = "Failed";

    /// <summary>The content is not ready; the member is WaitingForContent and resumes by itself.</summary>
    public const string WaitingForContent = "WaitingForContent";

    /// <summary>A rule held it (campaign not running yet, daily cap, quota, consent gate); the scheduled send picks it up later.</summary>
    public const string Held = "Held";

    /// <summary>The member is past their first message already, so nothing was sent.</summary>
    public const string AlreadyProcessed = "AlreadyProcessed";
}

/// <summary>The outcome of one manual RetryMessageAsync call.</summary>
public record CampaignMessageRetryResultDto(bool Sent, string Status, string? FailureReason);
