using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Data.SqlClient;

namespace WhatsAppSalesAutomation.Infrastructure.Settings;

/// <summary>
/// Keeps the Data Protection key ring (the keys that encrypt every saved secret) in the database table
/// [DataProtectionKeys] instead of a folder, so a redeploy, a server move or a cleaned app folder can never lose it.
/// Uses plain ADO.NET so the same repository works both inside DI and in AppSettingsConfigurationProvider, which runs
/// before the container exists. The table is created on first use (no EF migration needed). If the table is empty and
/// a legacy key folder (DataProtection:KeysPath or App_Data/keys) still holds keys, they are copied in once, so secrets
/// that are readable today stay readable.
/// </summary>
public sealed class DatabaseXmlRepository : IXmlRepository
{
    private readonly Func<string> _connectionString;
    private readonly string? _legacyFolder;
    private bool _ready;
    private readonly object _gate = new();

    public DatabaseXmlRepository(Func<string> connectionString, string? legacyFolder = null)
    {
        _connectionString = connectionString;
        _legacyFolder = legacyFolder;
    }

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        EnsureReady();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT [Xml] FROM [DataProtectionKeys] ORDER BY [Id]";
        using var reader = command.ExecuteReader();
        var list = new List<XElement>();
        while (reader.Read()) list.Add(XElement.Parse(reader.GetString(0)));
        return list;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        EnsureReady();
        Insert(friendlyName, element.ToString(SaveOptions.DisableFormatting));
    }

    private SqlConnection Open()
    {
        var connection = new SqlConnection(_connectionString());
        connection.Open();
        return connection;
    }

    private void Insert(string friendlyName, string xml)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO [DataProtectionKeys] ([FriendlyName],[Xml],[CreatedAtUtc]) VALUES (@n,@x,SYSUTCDATETIME())";
        command.Parameters.AddWithValue("@n", friendlyName ?? string.Empty);
        command.Parameters.AddWithValue("@x", xml);
        command.ExecuteNonQuery();
    }

    private void EnsureReady()
    {
        if (_ready) return;
        lock (_gate)
        {
            if (_ready) return;
            using (var connection = Open())
            {
                using var create = connection.CreateCommand();
                create.CommandText = @"IF OBJECT_ID(N'[dbo].[DataProtectionKeys]', N'U') IS NULL
CREATE TABLE [dbo].[DataProtectionKeys] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [FriendlyName] NVARCHAR(200) NOT NULL, [Xml] NVARCHAR(MAX) NOT NULL, [CreatedAtUtc] DATETIME2 NOT NULL)";
                create.ExecuteNonQuery();
                using var count = connection.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM [DataProtectionKeys]";
                var empty = (int)count.ExecuteScalar()! == 0;
                if (empty) ImportLegacyFolder();
            }
            _ready = true;
        }
    }

    private void ImportLegacyFolder()
    {
        if (string.IsNullOrWhiteSpace(_legacyFolder) || !Directory.Exists(_legacyFolder)) return;
        foreach (var file in Directory.GetFiles(_legacyFolder, "*.xml").OrderBy(f => f, StringComparer.Ordinal))
        {
            try { Insert(Path.GetFileNameWithoutExtension(file), XElement.Load(file).ToString(SaveOptions.DisableFormatting)); }
            catch { /* unreadable file: skip it, the rest still import */ }
        }
    }

    /// <summary>Points a Data Protection builder at this repository.</summary>
    public static void Use(Microsoft.Extensions.DependencyInjection.IServiceCollection services, DatabaseXmlRepository repo) =>
        Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions.Configure<KeyManagementOptions>(services, o => o.XmlRepository = repo);
}
