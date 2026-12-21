namespace WhatsAppSalesAutomation.Application.MessageTemplates;

/// <summary>
/// <paramref name="WhatsAppTemplateStatus"/> only reflects Meta's real review outcome once
/// <paramref name="MetaTemplateId"/> is non-null - a template that has never been pushed also shows
/// "Pending" (its default), which looks identical to "pushed and genuinely awaiting Meta's review"
/// unless a consumer checks MetaTemplateId too. A frontend status column should treat MetaTemplateId
/// == null as its own distinct "Not synced" state, not fold it into WhatsAppTemplateStatus's Pending.
/// </summary>
public record MessageTemplateDto(
    Guid Id,
    string Name,
    string Language,
    string Category,
    string WhatsAppTemplateName,
    string WhatsAppTemplateStatus,
    string BodyText,
    bool IsActive,
    DateTime CreatedAt,
    string? MetaTemplateId,
    Guid? HeaderMediaAssetId = null,
    bool HeaderOnMeta = false,
    string? HeaderImageFileName = null,
    string? HeaderImageUrl = null,
    string? HeaderImagePreviewUrl = null,
    string? WhatsAppBusinessAccountId = null);

/// <summary>One WhatsApp account the tenant has templates on. Name is only known for the account connected now.</summary>
public record MessageTemplateAccountDto(string Id, string? Name, bool IsCurrent, int TemplateCount);

/// <param name="CurrentAccountId">The account connected right now; null when WhatsApp is not connected.</param>
/// <param name="UnlinkedCount">Templates on Meta from before accounts were recorded; one Sync links them.</param>
public record MessageTemplateAccountsDto(string? CurrentAccountId, IReadOnlyList<MessageTemplateAccountDto> Accounts, int UnlinkedCount);

public record CreateMessageTemplateRequest(
    string Name,
    string Language,
    string Category,
    string WhatsAppTemplateName,
    string BodyText,
    Guid? HeaderMediaAssetId = null);

/// <summary>
/// <paramref name="WhatsAppTemplateName"/> is optional and, when given, only accepted while the
/// template has never been pushed to Meta yet (MetaTemplateId is still null) - Meta does not allow
/// renaming a template after creation, so neither does this system once that has happened. Its main
/// use is fixing a non-Meta-compliant name (e.g. one entered before this system started validating
/// the format) before the next sync attempts to push it and fails again.
///
/// <paramref name="Language"/> and <paramref name="Category"/> follow the same rule: optional, and a
/// change is only accepted while MetaTemplateId is still null. Meta treats (name, language) as a
/// template's identity and the edit path never sends a category, so once the template exists on
/// Meta the fix is a new template, not an edit.
/// </summary>
public record UpdateMessageTemplateRequest(
    string BodyText,
    bool IsActive,
    string? WhatsAppTemplateName = null,
    string? Language = null,
    string? Category = null,
    Guid? HeaderMediaAssetId = null,
    bool RemoveHeaderImage = false);

/// <summary>
/// A manual override of a template's review status, for a template that is NOT on Meta (never
/// pushed - e.g. against a Simulated provider where there is no real Meta review to sync). Refused (409)
/// for a template that has a MetaTemplateId: Meta is the authority there, and the next sync
/// (MessageTemplateSyncJob or the per-row Sync) would overwrite the value anyway.
/// </summary>
public record ReviewMessageTemplateRequest(string Status);

/// <summary>
/// Result of one full sync cycle against Meta - see MessageTemplateService.SyncWithMetaAsync's own
/// doc comment for the two phases this covers: push (local -&gt; Meta, create/update content) then
/// pull (Meta -&gt; local, status only). Local Campaign templates are authoritative for name/body/
/// category throughout - Meta is never the source of truth for what a template says, only for
/// whether it has been reviewed and approved.
/// <para><c>MissingOnMetaCount</c>: templates this system believed were on Meta (they held a Meta id) that the connected WhatsApp Business Account
/// does not have - deleted there, or the tenant connected another account since. They are reset to "not on Meta" and sent again in the same run.
/// <c>Connected</c> false (<c>NotConnectedReason</c>) or <c>ReadError</c> set means Meta was never asked or would not answer, so NOTHING was
/// changed - never to be read as "everything is synced".</para>
/// </summary>
public record TemplateSyncResultDto(
    int PushCandidateCount,
    int CreatedCount,
    int UpdatedCount,
    IReadOnlyList<TemplatePushFailureDto> PushFailures,
    int RemoteTemplateCount,
    int MatchedCount,
    int StatusUpdatedCount,
    IReadOnlyList<string> UnmatchedRemoteTemplateNames,
    int MissingOnMetaCount = 0,
    bool Connected = true,
    string? NotConnectedReason = null,
    string? ReadError = null,
    int ImportedCount = 0);

/// <summary>One local template Meta rejected during the push phase - e.g. an invalid name format
/// (Meta requires lowercase letters/digits/underscores only) or a policy violation. Reported, not
/// thrown, so one bad template does not abort the rest of the sync - same reasoning as
/// BulkPublishArticlesResultDto's FailedIds.</summary>
public record TemplatePushFailureDto(Guid TemplateId, string WhatsAppTemplateName, string ErrorMessage);

/// <summary>Result of syncing one template on demand (the per-row "Sync" button) - same push-then-pull
/// cycle as SyncWithMetaAsync, scoped to a single template. <paramref name="PushError"/> is set only
/// if this template's own push attempt failed (e.g. Meta rejected it), so a caller can surface that
/// specific reason immediately rather than the generic "did the status change" signal in Template.</summary>
public record MessageTemplateSyncOneResultDto(MessageTemplateDto Template, string? PushError);
