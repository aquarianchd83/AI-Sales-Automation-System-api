using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using WhatsAppSalesAutomation.Infrastructure.Settings;

namespace WhatsAppSalesAutomation.Infrastructure.WhatsApp;

/// <summary>Display name of a tenant's own number, read and requested with the tenant's stored token (manual or Connect with Meta).</summary>
public class TenantWhatsAppDisplayName : ITenantWhatsAppDisplayName
{
    private readonly HttpClient _http;
    private readonly ApplicationDbContext _context;
    private readonly IDataProtectionProvider _dataProtection;

    public TenantWhatsAppDisplayName(HttpClient http, ApplicationDbContext context, IDataProtectionProvider dataProtection)
    {
        _http = http;
        _context = context;
        _dataProtection = dataProtection;
        _http.Timeout = TimeSpan.FromSeconds(20);
    }

    public async Task<WhatsAppDisplayNameDto> GetAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var (root, phoneId, token, problem) = await LoadAsync(tenantId, cancellationToken);
        return problem is not null ? WhatsAppDisplayNameClient.Unavailable(problem)
            : await WhatsAppDisplayNameClient.GetAsync(_http, root!, phoneId!, token!, cancellationToken);
    }

    public async Task<WhatsAppDisplayNameDto> RequestAsync(Guid tenantId, string displayName, CancellationToken cancellationToken = default)
    {
        var (root, phoneId, token, problem) = await LoadAsync(tenantId, cancellationToken);
        return problem is not null ? WhatsAppDisplayNameClient.Unavailable(problem)
            : await WhatsAppDisplayNameClient.RequestAsync(_http, root!, phoneId!, token!, displayName, cancellationToken);
    }

    private async Task<(Uri? Root, string? PhoneId, string? Token, string? Problem)> LoadAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var row = await _context.TenantWhatsAppConfigs.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.TenantId == tenantId, cancellationToken);
        if (row is null || string.IsNullOrWhiteSpace(row.PhoneNumberId) || row.AccessToken is null)
            return (null, null, null, "Connect your WhatsApp number first. The display name can be set after that.");
        try
        {
            var token = AppSettingsSecretProtection.CreateProtector(_dataProtection).Unprotect(row.AccessToken);
            var baseUrl = row.ApiBaseUrl.EndsWith('/') ? row.ApiBaseUrl : row.ApiBaseUrl + "/";
            return (new Uri(new Uri(baseUrl), row.ApiVersion + "/"), row.PhoneNumberId, token, null);
        }
        catch (Exception)
        {
            return (null, null, null, "The saved WhatsApp connection could not be read. Please connect your number again.");
        }
    }
}
