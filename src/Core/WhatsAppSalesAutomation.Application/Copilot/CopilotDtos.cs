using FluentValidation;

namespace WhatsAppSalesAutomation.Application.Copilot;

/// <summary>One turn of the chat. <paramref name="Role"/> is "user" or "assistant".</summary>
public sealed record CopilotMessageDto(string Role, string Content);

/// <summary>The conversation so far, oldest first; the last message is the new question.</summary>
public sealed record CopilotChatRequest(IReadOnlyList<CopilotMessageDto> Messages);

/// <summary>
/// What Copilot answers. <paramref name="Available"/> is false when no real AI is switched on for the platform (the answer then says so in plain words),
/// <paramref name="Sources"/> names the parts of the app the answer was based on, and <paramref name="LockedModules"/> the modules the plan does not include.
/// </summary>
public sealed record CopilotChatReply(string Reply, bool Available, IReadOnlyList<string> Sources, IReadOnlyList<string> LockedModules);

public static class CopilotLimits
{
    public const int MaxMessages = 12;
    public const int MaxQuestionLength = 1000;
}

public sealed class CopilotChatRequestValidator : AbstractValidator<CopilotChatRequest>
{
    public CopilotChatRequestValidator()
    {
        RuleFor(x => x.Messages).NotEmpty().WithMessage("Type a question first.")
            .Must(m => m is null || m.Count <= CopilotLimits.MaxMessages * 2).WithMessage("This chat is getting long. Start a new chat to continue.");
        RuleFor(x => x.Messages).Must(m => m is null || m.Count == 0 || string.Equals(m[^1].Role, "user", StringComparison.OrdinalIgnoreCase))
            .WithMessage("The last message must be your question.");
        RuleForEach(x => x.Messages).ChildRules(m =>
        {
            m.RuleFor(x => x.Role).Must(r => string.Equals(r, "user", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "assistant", StringComparison.OrdinalIgnoreCase))
                .WithMessage("Each message must come from you or from Copilot.");
            m.RuleFor(x => x.Content).NotEmpty().WithMessage("Type a question first.")
                .MaximumLength(CopilotLimits.MaxQuestionLength * 4).WithMessage("That message is too long. Please shorten it.");
        });
    }
}
