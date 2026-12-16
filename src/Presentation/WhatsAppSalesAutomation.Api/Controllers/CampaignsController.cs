using WhatsAppSalesAutomation.Domain.Enums;
using WhatsAppSalesAutomation.Api.Filters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Campaigns;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Application.Messaging;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

[ApiController]
[RequiresFeature(PlatformFeature.Campaigns)]
[Route("api/v1/campaigns")]
[Authorize]
public class CampaignsController : ControllerBase
{
    private readonly ICampaignService _campaignService;
    private readonly ICampaignSendService _sendService;
    private readonly ICurrentUserService _currentUser;

    public CampaignsController(ICampaignService campaignService, ICampaignSendService sendService, ICurrentUserService currentUser)
    {
        _campaignService = campaignService;
        _sendService = sendService;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<CampaignDto>>> GetPaged([FromQuery] PagedRequest request, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetPagedAsync(request, cancellationToken));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<CampaignDto>> GetById(Guid id, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetByIdAsync(id, cancellationToken));

    [HttpPost]
    public async Task<ActionResult<CampaignDto>> Create([FromBody] CreateCampaignRequest request, CancellationToken cancellationToken)
    {
        var createdBy = _currentUser.UserId ?? throw new InvalidOperationException("Authenticated request has no user id claim.");
        var result = await _campaignService.CreateAsync(request, createdBy, cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = result.Id }, result);
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<CampaignDto>> Update(Guid id, [FromBody] UpdateCampaignRequest request, CancellationToken cancellationToken)
        => Ok(await _campaignService.UpdateAsync(id, request, cancellationToken));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await _campaignService.DeleteAsync(id, cancellationToken);
        return NoContent();
    }

    [HttpPost("{id:guid}/retire")]
    public async Task<ActionResult<CampaignDto>> Retire(Guid id, [FromBody] RetireCampaignRequest request, CancellationToken cancellationToken)
        => Ok(await _campaignService.RetireAsync(id, request, cancellationToken));

    /// <summary>Adds the step at this StepType's position, or replaces it if one already exists there.</summary>
    [HttpPost("{id:guid}/steps")]
    public async Task<ActionResult<CampaignDto>> UpsertStep(Guid id, [FromBody] UpsertCampaignStepRequest request, CancellationToken cancellationToken)
        => Ok(await _campaignService.UpsertStepAsync(id, request, cancellationToken));

    [HttpDelete("{id:guid}/steps/{stepType}")]
    public async Task<ActionResult<CampaignDto>> RemoveStep(Guid id, string stepType, CancellationToken cancellationToken)
        => Ok(await _campaignService.RemoveStepAsync(id, stepType, cancellationToken));

    [HttpPost("{id:guid}/audience")]
    public async Task<ActionResult<SetCampaignAudienceResultDto>> SetAudience(Guid id, [FromBody] SetCampaignAudienceRequest request, CancellationToken cancellationToken)
        => Ok(await _campaignService.SetAudienceAsync(id, request, cancellationToken));

    /// <summary>The roster behind SetAudience's counts - who is attached, and their status/step.</summary>
    [HttpGet("{id:guid}/audience")]
    public async Task<ActionResult<PagedResult<CampaignAudienceMemberDto>>> GetAudience(Guid id, [FromQuery] PagedRequest request, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetAudienceAsync(id, request, cancellationToken));

    /// <summary>One attached customer's journey through this campaign: consent, campaign status and every message, first step first.</summary>
    [HttpGet("{id:guid}/audience/{customerId:guid}/journey")]
    public async Task<ActionResult<CampaignCustomerJourneyDto>> GetCustomerJourney(Guid id, Guid customerId, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetCustomerJourneyAsync(id, customerId, cancellationToken));

    [HttpPost("{id:guid}/start")]
    public async Task<ActionResult<CampaignDto>> Start(Guid id, CancellationToken cancellationToken)
        => Ok(await _campaignService.StartAsync(id, cancellationToken));

    /// <summary>How a Scheduled campaign gets picked up: scheduler on/off and how often it checks. Meant for the campaign page.</summary>
    [HttpGet("{id:guid}/start-info")]
    public async Task<ActionResult<CampaignStartInfoDto>> GetStartInfo(Guid id, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetStartInfoAsync(id, cancellationToken));

    /// <summary>Skips the wait for a Scheduled campaign: it becomes Running and its first sends go out now.</summary>
    [HttpPost("{id:guid}/start-now")]
    public async Task<ActionResult<CampaignDto>> StartNow(Guid id, CancellationToken cancellationToken)
    {
        var dto = await _campaignService.StartNowAsync(id, cancellationToken);
        await _sendService.ProcessInitialSendsAsync(id, cancellationToken);
        return Ok(dto);
    }

    [HttpPost("{id:guid}/pause")]
    public async Task<ActionResult<CampaignDto>> Pause(Guid id, CancellationToken cancellationToken)
        => Ok(await _campaignService.PauseAsync(id, cancellationToken));

    [HttpPost("{id:guid}/resume")]
    public async Task<ActionResult<CampaignDto>> Resume(Guid id, CancellationToken cancellationToken)
        => Ok(await _campaignService.ResumeAsync(id, cancellationToken));

    [HttpPost("{id:guid}/stop")]
    public async Task<ActionResult<CampaignDto>> Stop(Guid id, CancellationToken cancellationToken)
        => Ok(await _campaignService.StopAsync(id, cancellationToken));

    [HttpGet("{id:guid}/progress")]
    public async Task<ActionResult<CampaignProgressDto>> GetProgress(Guid id, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetProgressAsync(id, cancellationToken));

    /// <summary>Every message this campaign has sent, newest first - the per-send detail behind
    /// GetAudience's roster.</summary>
    [HttpGet("{id:guid}/history")]
    public async Task<ActionResult<PagedResult<CampaignMessageHistoryEntryDto>>> GetHistory(Guid id, [FromQuery] CampaignHistoryQuery query, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetHistoryAsync(id, query, cancellationToken));

    /// <summary>Who the first message cannot reach because of consent. Meant for the Start confirmation.</summary>
    [HttpGet("{id:guid}/consent-check")]
    public async Task<ActionResult<CampaignConsentCheckDto>> GetConsentCheck(Guid id, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetConsentCheckAsync(id, cancellationToken));

    /// <summary>Per-step delivery breakdown across the audience.</summary>
    [HttpGet("{id:guid}/steps/delivery")]
    public async Task<ActionResult<IReadOnlyList<CampaignStepDeliverySummaryDto>>> GetStepDelivery(Guid id, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetStepDeliverySummaryAsync(id, cancellationToken));

    /// <summary>Each audience member's outcome for one step: received, failed, still to come, or never.</summary>
    [HttpGet("{id:guid}/steps/{stepNumber:int}/recipients")]
    public async Task<ActionResult<PagedResult<CampaignStepRecipientDto>>> GetStepRecipients(Guid id, int stepNumber, [FromQuery] CampaignStepRecipientQuery query, CancellationToken cancellationToken)
        => Ok(await _campaignService.GetStepRecipientsAsync(id, stepNumber, query, cancellationToken));

    /// <summary>Resends every Failed message of one step.</summary>
    [HttpPost("{id:guid}/steps/{stepNumber:int}/resend-failed")]
    public async Task<ActionResult<SendRunResult>> ResendFailedForStep(Guid id, int stepNumber, CancellationToken cancellationToken)
        => Ok(await _sendService.ResendFailedForStepAsync(id, stepNumber, cancellationToken));

    /// <summary>Sends the next step now, skipping the follow-up delay: to the given customers, or to everyone
    /// still Pending or awaiting a follow-up when none are named. Running campaigns only.</summary>
    [HttpPost("{id:guid}/force-next-step")]
    public async Task<ActionResult<SendRunResult>> ForceNextStep(Guid id, [FromBody] ForceNextStepRequest? request, CancellationToken cancellationToken)
        => Ok(await _sendService.ForceNextStepAsync(id, request?.CustomerIds, cancellationToken));

    /// <summary>Manually retries one Failed message, regardless of how many times it already failed.</summary>
    [HttpPost("{id:guid}/messages/{messageId:guid}/retry")]
    public async Task<ActionResult<CampaignMessageRetryResultDto>> RetryMessage(Guid id, Guid messageId, CancellationToken cancellationToken)
        => Ok(await _sendService.RetryMessageAsync(id, messageId, cancellationToken));
}

/// <summary>
/// Runs the send pipeline immediately instead of waiting for Hangfire's next tick - useful in dev/
/// test where waiting a real minute per step is friction, and occasionally in production to nudge a
/// backlog. Kept as its own controller/route group (rather than nested under CampaignsController) so
/// its Admin-only authorization is visible at a glance rather than mixed in with the broader campaign
/// CRUD policy.
/// </summary>
[ApiController]
[RequiresFeature(PlatformFeature.Campaigns)]
[Route("api/v1/campaigns/ops")]
[Authorize(Roles = AppRoles.Admin)]
public class CampaignOpsController : ControllerBase
{
    private readonly ICampaignSendService _sendService;

    public CampaignOpsController(ICampaignSendService sendService)
    {
        _sendService = sendService;
    }

    [HttpPost("run-jobs")]
    public async Task<ActionResult<RunJobsResultDto>> RunJobs(CancellationToken cancellationToken)
    {
        var initial = await _sendService.ProcessInitialSendsAsync(cancellationToken: cancellationToken);
        var followUps = await _sendService.ProcessFollowUpsAsync(cancellationToken: cancellationToken);
        var retries = await _sendService.RetryFailedSendsAsync(cancellationToken: cancellationToken);

        return Ok(new RunJobsResultDto(initial, followUps, retries));
    }
}

public record RunJobsResultDto(SendRunResult InitialSends, SendRunResult FollowUps, SendRunResult Retries);

/// <summary>Body of POST campaigns/{id}/force-next-step. Null or empty <see cref="CustomerIds"/> means everyone eligible.</summary>
public record ForceNextStepRequest(IReadOnlyList<Guid>? CustomerIds);
