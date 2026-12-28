using System.Xml.Linq;
using Dapper;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Options;
using OmniHub.Platform.Data;

namespace OmniHub.ControlPlane.Module;

internal sealed class PostgresXmlRepository(ITenantDbRouter dbRouter, TimeProvider timeProvider) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var conn = dbRouter.OpenControlPlaneConnectionAsync().GetAwaiter().GetResult();
        var rows = conn.Query<string>(
            """
            SELECT xml
            FROM control_plane.data_protection_keys
            ORDER BY created_at ASC;
            """);

        var elements = new List<XElement>();
        foreach (var xml in rows)
        {
            if (!string.IsNullOrWhiteSpace(xml))
            {
                elements.Add(XElement.Parse(xml));
            }
        }

        return elements;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);

        using var conn = dbRouter.OpenControlPlaneConnectionAsync().GetAwaiter().GetResult();
        conn.Execute(
            """
            INSERT INTO control_plane.data_protection_keys (key_id, friendly_name, xml, created_at)
            VALUES (@KeyId, @FriendlyName, @Xml, @Now);
            """,
            new
            {
                KeyId = Guid.CreateVersion7(),
                FriendlyName = friendlyName ?? string.Empty,
                Xml = element.ToString(SaveOptions.DisableFormatting),
                Now = timeProvider.GetUtcNow(),
            });
    }
}

internal sealed class ConfigurePostgresDataProtectionKeys(ITenantDbRouter dbRouter, TimeProvider timeProvider)
    : IConfigureOptions<KeyManagementOptions>
{
    public void Configure(KeyManagementOptions options) =>
        options.XmlRepository = new PostgresXmlRepository(dbRouter, timeProvider);
}
