using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace WhatsAppSalesAutomation.Infrastructure.Settings;

/// <summary>
/// Shared Data Protection setup for encrypting AppSettingCatalog IsSecret values at rest, used two
/// ways: through DI (AppSettingsStore, via the app's own IDataProtectionProvider registered in
/// Program.cs) and standalone (AppSettingsConfigurationProvider, which runs before the DI container
/// exists - see its own doc comment). Both call <see cref="CreateProtector"/> with the same purpose
/// string against the same on-disk key ring, so either one can decrypt what the other encrypted.
/// Keys live under App_Data/keys - local disk, same convention as LocalFileMediaStorageService's
/// App_Data/media - so the encryption key itself never needs to live in appsettings.json, source
/// control, or a cloud secret store.
/// </summary>
public static class AppSettingsSecretProtection
{
    private const string Purpose = "WhatsAppSalesAutomation.AppSettings.Secrets.v1";

    /// <summary>Shared with Program.cs's own AddDataProtection().SetApplicationName(...) call, so
    /// the DI-registered provider and this class's standalone one derive keys the same way.</summary>
    public const string ApplicationName = "WhatsAppSalesAutomation";

    /// <summary>Config key that moves the key ring out of the app folder, e.g. D:\\AiSaarthiKeys on an IIS server.</summary>
    public const string KeysPathConfigKey = "DataProtection:KeysPath";

    public static string KeyRingPath(string contentRootPath) => Path.Combine(contentRootPath, "App_Data", "keys");

    /// <summary>The key ring folder: <c>DataProtection:KeysPath</c> when set (a folder outside the deployed app, so a
    /// redeploy cannot wipe it), otherwise <c>App_Data/keys</c> under the app folder. A relative KeysPath is taken
    /// from the app folder.</summary>
    public static string ResolveKeyRingPath(string? configuredPath, string contentRootPath) =>
        string.IsNullOrWhiteSpace(configuredPath)
            ? KeyRingPath(contentRootPath)
            : Path.GetFullPath(configuredPath.Trim(), contentRootPath);

    /// <summary>True when the ring sits inside the app folder, where a redeploy that cleans the folder deletes it.</summary>
    public static bool IsInsideAppFolder(string keyRingPath, string contentRootPath)
    {
        var root = Path.GetFullPath(contentRootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(keyRingPath).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>For use inside DI, where an IDataProtectionProvider is already registered against
    /// the same key ring (see Program.cs's AddDataProtection().PersistKeysToFileSystem(...) call).</summary>
    public static IDataProtector CreateProtector(IDataProtectionProvider provider) => provider.CreateProtector(Purpose);

    /// <summary>For use outside DI (AppSettingsConfigurationProvider.Load(), which runs while the
    /// host is still being built). Builds a standalone provider pointed at the same key ring path
    /// and application name so it decrypts exactly what the DI-registered provider encrypted.</summary>
    public static IDataProtector CreateStandaloneProtector(string contentRootPath, string? keyRingPath = null, Func<string>? connectionString = null)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var builder = services.AddDataProtection().SetApplicationName(ApplicationName);
        if (connectionString is not null)
            DatabaseXmlRepository.Use(services, new DatabaseXmlRepository(connectionString, keyRingPath ?? KeyRingPath(contentRootPath)));
        else
            builder.PersistKeysToFileSystem(new DirectoryInfo(keyRingPath ?? KeyRingPath(contentRootPath)));

        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose);
    }
}
