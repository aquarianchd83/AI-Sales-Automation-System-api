namespace WhatsAppSalesAutomation.Application.Platform;

/// <summary>What one provider says it offers right now.</summary>
/// <param name="Checked">False when the provider could not be asked (no key, switched off, unreachable, rejected the key, or one we cannot list): nothing may be concluded from it.</param>
public record ProviderModelListDto(string Provider, bool Checked, string Message, IReadOnlySet<string> ModelIds);

/// <summary>Asks a provider's own API which models it currently lists. Read-only and free; never throws and never returns or logs the key.</summary>
public interface IProviderModelLister
{
    Task<ProviderModelListDto> ListAsync(string provider, CancellationToken cancellationToken);
}
