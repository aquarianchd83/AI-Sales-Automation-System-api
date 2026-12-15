namespace WhatsAppSalesAutomation.Application.Settings;

/// <summary>Whether the saved secrets (app secrets, tokens, API keys) can still be read. They become unreadable when the
/// server's encryption key folder is lost, for example when a redeploy wipes it.</summary>
public record SecretHealthDto(int UnreadableCount, IReadOnlyList<string> UnreadableKeys, bool KeysFolderInsideApp, string Message);

public interface ISecretHealthService
{
    Task<SecretHealthDto> CheckAsync(CancellationToken cancellationToken = default);
}
