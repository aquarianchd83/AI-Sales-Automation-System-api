using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Settings;
using WhatsAppSalesAutomation.Infrastructure.Persistence;

namespace WhatsAppSalesAutomation.Infrastructure.Settings;

/// <summary>Where the encryption key folder is, and whether it sits inside the deployed app folder (registered once at startup).</summary>
public record SecretKeyRingInfo(string Path, bool InsideAppFolder);

public class SecretHealthService : ISecretHealthService
{
    private readonly ApplicationDbContext _context;
    private readonly IDataProtectionProvider _provider;
    private readonly SecretKeyRingInfo _ring;

    public SecretHealthService(ApplicationDbContext context, IDataProtectionProvider provider, SecretKeyRingInfo ring)
    {
        _context = context;
        _provider = provider;
        _ring = ring;
    }

    public async Task<SecretHealthDto> CheckAsync(CancellationToken cancellationToken = default)
    {
        var rows = await _context.AppSettings.AsNoTracking()
            .Where(s => s.IsSecret && s.Value != null)
            .Select(s => new { s.Key, s.Value })
            .ToListAsync(cancellationToken);

        var protector = AppSettingsSecretProtection.CreateProtector(_provider);
        var unreadable = new List<string>();
        foreach (var row in rows)
        {
            try { protector.Unprotect(row.Value!); }
            catch { unreadable.Add(row.Key); }
        }

        var message = unreadable.Count == 0
            ? string.Empty
            : "Some saved secrets can no longer be read by the server, usually because its encryption key folder was lost during an update. "
              + "Please enter them again and save. Ask your server admin to keep the key folder outside the app folder so this does not repeat.";

        return new SecretHealthDto(unreadable.Count, unreadable, _ring.InsideAppFolder, message);
    }
}
