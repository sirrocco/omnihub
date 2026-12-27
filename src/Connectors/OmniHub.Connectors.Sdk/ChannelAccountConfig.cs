using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Sdk;

/// <summary>
/// Per-tenant, per-channel-account connection configuration resolved dynamically at runtime.
/// Overrides <see cref="ToString"/> to prevent accidental secret leakage in logs or telemetry (Secure by Design).
/// </summary>
public sealed record ChannelAccountConfig(
    TenantId TenantId,
    string ChannelId,
    string ChannelAccountId,
    Uri BaseUrl,
    string AccessToken,
    string WebhookSecret,
    IReadOnlyDictionary<string, string>? Settings = null)
{
    public override string ToString() =>
        $"ChannelAccountConfig {{ TenantId = {TenantId}, ChannelId = {ChannelId}, ChannelAccountId = {ChannelAccountId}, BaseUrl = {BaseUrl}, AccessToken = [REDACTED], WebhookSecret = [REDACTED] }}";
}

/// <summary>
/// Resolves encrypted per-tenant store/carrier credentials and endpoints outside the connector assembly
/// so connectors stay DB-free while supporting unlimited shops per tenant.
/// </summary>
public interface IChannelAccountConfigResolver
{
    ValueTask<ChannelAccountConfig> GetRequiredConfigAsync(
        TenantId tenantId,
        string channelId,
        string channelAccountId,
        CancellationToken ct = default);
}
