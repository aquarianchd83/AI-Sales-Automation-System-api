using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Constants;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>CRUD over the AI provider model catalogue (Google, Anthropic, OpenAI, ...). PlatformSuperAdmin only.</summary>
[ApiController]
[Route("api/v1/platform/ai-provider-models")]
[Authorize(Roles = AppRoles.PlatformSuperAdmin)]
public class PlatformAiProviderModelsController : ControllerBase
{
    private readonly IAiProviderModelService _models;
    private readonly IAiModelRefreshService _refresh;
    private readonly ICurrentUserService _currentUser;

    public PlatformAiProviderModelsController(IAiProviderModelService models, IAiModelRefreshService refresh, ICurrentUserService currentUser)
    {
        _models = models;
        _refresh = refresh;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AiProviderModelDto>>> GetAll([FromQuery] string? provider, [FromQuery] string? search, CancellationToken cancellationToken)
        => Ok(await _models.GetAllAsync(provider, search, cancellationToken));

    [HttpPost]
    public async Task<ActionResult<AiProviderModelDto>> Create([FromBody] SaveAiProviderModelRequest request, CancellationToken cancellationToken)
        => Ok(await _models.CreateAsync(request, ActorUserId, ActorEmail, cancellationToken));

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<AiProviderModelDto>> Update(Guid id, [FromBody] SaveAiProviderModelRequest request, CancellationToken cancellationToken)
        => Ok(await _models.UpdateAsync(id, request, ActorUserId, ActorEmail, cancellationToken));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await _models.DeleteAsync(id, ActorUserId, ActorEmail, cancellationToken);
        return NoContent();
    }

    /// <summary>When the list was last refreshed and the automatic refresh setting.</summary>
    [HttpGet("refresh-status")]
    public async Task<ActionResult<AiModelRefreshStatusDto>> RefreshStatus(CancellationToken cancellationToken)
        => Ok(await _refresh.GetStatusAsync(cancellationToken));

    /// <summary>Asks each provider which models it still offers and removes the ones it no longer does (never one that is still selected).</summary>
    [HttpPost("refresh")]
    public async Task<ActionResult<AiModelRefreshResultDto>> Refresh(CancellationToken cancellationToken)
        => Ok(await _refresh.RefreshAsync(ActorUserId, ActorEmail, automatic: false, cancellationToken));

    [HttpPut("refresh-settings")]
    public async Task<ActionResult<AiModelRefreshStatusDto>> UpdateRefreshSettings([FromBody] UpdateAiModelRefreshRequest request, CancellationToken cancellationToken)
        => Ok(await _refresh.UpdateAutoRefreshAsync(request, ActorUserId, ActorEmail, cancellationToken));

    private Guid ActorUserId => _currentUser.UserId ?? throw new InvalidOperationException("No authenticated user.");

    private string ActorEmail => _currentUser.Email ?? string.Empty;
}
