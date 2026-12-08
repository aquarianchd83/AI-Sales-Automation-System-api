using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WhatsAppSalesAutomation.Application.Copilot;

namespace WhatsAppSalesAutomation.Api.Controllers;

/// <summary>The in-app Copilot chat: read-only answers about the signed-in business's own data. See <see cref="CopilotService"/>.</summary>
[ApiController]
[Route("api/v1/copilot")]
[Authorize]
public class CopilotController : ControllerBase
{
    private readonly ICopilotService _copilot;

    public CopilotController(ICopilotService copilot) => _copilot = copilot;

    [HttpPost("chat")]
    public async Task<ActionResult<CopilotChatReply>> Chat([FromBody] CopilotChatRequest request, CancellationToken cancellationToken)
        => Ok(await _copilot.AskAsync(request, cancellationToken));
}
