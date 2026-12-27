using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Sdk;

public enum ChannelFieldKind
{
    Text,
    Url,
    Secret,
    Number,
    Select,
}

public sealed record ChannelFieldDescriptor(
    string Key,
    string Label,
    ChannelFieldKind Kind,
    bool Required = false,
    string? Placeholder = null,
    string? HelpText = null,
    IReadOnlyList<string>? Options = null);

/// <summary>
/// Self-describing configuration schema declared by each connector so the API, database,
/// and frontend render channel-specific settings dynamically without per-channel UI or SQL changes.
/// </summary>
public interface IChannelDescriptor
{
    string ChannelId { get; }
    string DisplayName { get; }
    string Kind { get; }
    bool SupportsListingSync { get; }
    IReadOnlyList<ChannelFieldDescriptor> ConfigFields { get; }
}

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
    IReadOnlyDictionary<string, string>? Settings = null,
    IReadOnlyDictionary<string, string>? Secrets = null)
{
    public override string ToString() =>
        $"ChannelAccountConfig {{ TenantId = {TenantId}, ChannelId = {ChannelId}, ChannelAccountId = {ChannelAccountId}, BaseUrl = {BaseUrl}, AccessToken = [REDACTED], WebhookSecret = [REDACTED], Secrets = [REDACTED] }}";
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
