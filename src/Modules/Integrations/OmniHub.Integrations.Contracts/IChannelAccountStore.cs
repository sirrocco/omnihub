using OmniHub.Platform.Abstractions;

namespace OmniHub.Integrations.Contracts;

public sealed record ChannelFieldDescriptorDto(
    string Key,
    string Label,
    string Kind,
    bool Required,
    string? Placeholder = null,
    string? HelpText = null,
    IReadOnlyList<string>? Options = null);

public sealed record ChannelDescriptorDto(
    string ChannelId,
    string DisplayName,
    string Kind,
    bool SupportsListingSync,
    IReadOnlyList<ChannelFieldDescriptorDto> ConfigFields);

public sealed record ChannelAccountSummaryDto(
    string ChannelId,
    string AccountId,
    string DisplayName,
    string BaseUrl,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<string> ConfiguredSecrets,
    bool Enabled,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Decrypted per-tenant store configuration for internal worker execution only.
/// Redacts all secrets in <see cref="ToString"/> (Secure by Design).
/// </summary>
public sealed record ResolvedChannelAccountDto(
    TenantId TenantId,
    string ChannelId,
    string AccountId,
    string BaseUrl,
    string AccessToken,
    string WebhookSecret,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyDictionary<string, string> Secrets)
{
    public override string ToString() =>
        $"ResolvedChannelAccountDto {{ TenantId = {TenantId}, ChannelId = {ChannelId}, AccountId = {AccountId}, BaseUrl = {BaseUrl}, AccessToken = [REDACTED], WebhookSecret = [REDACTED], Secrets = [REDACTED] }}";
}

public sealed record CreateChannelAccountCommand(
    TenantId TenantId,
    string ChannelId,
    string DisplayName,
    string BaseUrl,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyDictionary<string, string> Secrets,
    bool Enabled = true);

public sealed record UpsertChannelAccountCommand(
    TenantId TenantId,
    string ChannelId,
    string AccountId,
    string DisplayName,
    string BaseUrl,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyDictionary<string, string> Secrets,
    bool Enabled = true);

public interface IChannelAccountStore
{
    IReadOnlyList<ChannelDescriptorDto> ListChannelDescriptors();
    ChannelDescriptorDto? FindChannelDescriptor(string channelId);
    Task<IReadOnlyList<ChannelAccountSummaryDto>> ListAccountsAsync(TenantId tenantId, CancellationToken ct = default);
    Task<ChannelAccountSummaryDto> CreateAccountAsync(CreateChannelAccountCommand command, CancellationToken ct = default);
    Task<ChannelAccountSummaryDto> UpsertAccountAsync(UpsertChannelAccountCommand command, CancellationToken ct = default);
    Task<bool> DeleteAccountAsync(TenantId tenantId, string channelId, string accountId, CancellationToken ct = default);
    Task<ResolvedChannelAccountDto> GetResolvedAccountAsync(TenantId tenantId, string channelId, string accountId, CancellationToken ct = default);
}
