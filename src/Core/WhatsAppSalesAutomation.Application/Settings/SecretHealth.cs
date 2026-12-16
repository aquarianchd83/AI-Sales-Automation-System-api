namespace WhatsAppSalesAutomation.Application.Settings;

/// <summary>One place in the app whose saved keys can't be read. <paramref name="Module"/> is a stable id the screens match on
/// (platform-whatsapp, razorpay, email, sms, ai, storage, meta-ads, tenants, other).</summary>
public record SecretHealthItemDto(string Module, string Label, string Affects, int Count, IReadOnlyList<string> Keys);

/// <summary>Whether the saved secrets (app secrets, tokens, API keys) can still be read. They become unreadable when the
/// server's encryption key folder is lost, for example when a redeploy wipes it.</summary>
public record SecretHealthDto(
    int UnreadableCount, IReadOnlyList<string> UnreadableKeys, bool KeysFolderInsideApp, string Message,
    IReadOnlyList<SecretHealthItemDto>? Items = null);

public interface ISecretHealthService
{
    Task<SecretHealthDto> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>Checks, and when anything is unreadable emails the platform operators (and raises the in-app alert), at most once a day.</summary>
    Task<bool> CheckAndNotifyAsync(CancellationToken cancellationToken = default);
}
