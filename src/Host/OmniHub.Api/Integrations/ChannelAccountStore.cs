using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Api.Integrations;

internal sealed record ChannelAccountSummaryDto(
    string ChannelId,
    string AccountId,
    string DisplayName,
    string BaseUrl,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<string> ConfiguredSecrets,
    bool Enabled,
    DateTimeOffset UpdatedAt);

internal sealed record UpsertChannelAccountCommand(
    TenantId TenantId,
    string ChannelId,
    string AccountId,
    string DisplayName,
    string BaseUrl,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyDictionary<string, string> Secrets,
    bool Enabled = true);

internal interface IChannelAccountStore
{
    Task<IReadOnlyList<ChannelAccountSummaryDto>> ListAccountsAsync(TenantId tenantId, CancellationToken ct = default);
    Task<ChannelAccountSummaryDto> UpsertAccountAsync(UpsertChannelAccountCommand command, CancellationToken ct = default);
    Task<bool> DeleteAccountAsync(TenantId tenantId, string channelId, string accountId, CancellationToken ct = default);
}

internal sealed class PostgresChannelAccountStore(
    ITenantDbRouter dbRouter,
    IDataProtectionProvider dataProtectionProvider,
    IConfiguration configuration,
    TimeProvider timeProvider) : IChannelAccountStore, IChannelAccountConfigResolver
{
    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector("OmniHub.ChannelAccounts.Secrets.v1");

    public async Task<IReadOnlyList<ChannelAccountSummaryDto>> ListAccountsAsync(TenantId tenantId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<AccountSummaryRow>(
            new CommandDefinition(
                """
                SELECT channel_id AS ChannelId,
                       account_id AS AccountId,
                       display_name AS DisplayName,
                       base_url AS BaseUrl,
                       settings_json::text AS SettingsJson,
                       secret_keys AS SecretKeys,
                       enabled AS Enabled,
                       updated_at AS UpdatedAt
                FROM channel_accounts
                WHERE tenant_id = @TenantId
                ORDER BY channel_id ASC, account_id ASC;
                """,
                new { TenantId = tenantId.Value },
                cancellationToken: ct)).ConfigureAwait(false);

        return rows.Select(ToSummaryDto).ToArray();
    }

    public async Task<ChannelAccountSummaryDto> UpsertAccountAsync(
        UpsertChannelAccountCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        var channelId = command.ChannelId.Trim().ToLowerInvariant();
        var accountId = command.AccountId.Trim();
        if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(accountId))
        {
            throw new ArgumentException("ChannelId and AccountId are required.");
        }

        var allowLocal = configuration.GetValue("Connectors:AllowLocalEndpoints", false) ||
                         configuration.GetValue($"Connectors:{channelId}:AllowLocalEndpoints", false);
        var validatedUri = OutboundUrlValidator.ValidateAndParse(command.BaseUrl, allowLocal);

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        // Preserve existing encrypted secrets when updating non-secret settings (blank secret inputs do not wipe stored tokens).
        var existingEncrypted = await tx.Connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition(
                """
                SELECT encrypted_secrets
                FROM channel_accounts
                WHERE tenant_id = @TenantId AND channel_id = @ChannelId AND account_id = @AccountId
                FOR UPDATE;
                """,
                new { TenantId = command.TenantId.Value, ChannelId = channelId, AccountId = accountId },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        var mergedSecrets = DecryptSecrets(existingEncrypted);
        foreach (var (key, value) in command.Secrets)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                mergedSecrets[key] = value.Trim();
            }
        }

        var cleanSettings = command.Settings
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);

        var settingsJson = JsonSerializer.Serialize(cleanSettings);
        var encryptedSecrets = mergedSecrets.Count > 0
            ? _protector.Protect(JsonSerializer.Serialize(mergedSecrets))
            : string.Empty;
        var secretKeys = mergedSecrets.Keys.Order(StringComparer.Ordinal).ToArray();
        var displayName = string.IsNullOrWhiteSpace(command.DisplayName) ? accountId : command.DisplayName.Trim();

        var saved = await tx.Connection.QuerySingleAsync<AccountSummaryRow>(
            new CommandDefinition(
                """
                INSERT INTO channel_accounts (
                    tenant_id, channel_id, account_id, display_name, base_url,
                    settings_json, encrypted_secrets, secret_keys, enabled, created_at, updated_at
                )
                VALUES (
                    @TenantId, @ChannelId, @AccountId, @DisplayName, @BaseUrl,
                    @SettingsJson::jsonb, @EncryptedSecrets, @SecretKeys, @Enabled, @Now, @Now
                )
                ON CONFLICT (tenant_id, channel_id, account_id)
                DO UPDATE SET
                    display_name = EXCLUDED.display_name,
                    base_url = EXCLUDED.base_url,
                    settings_json = EXCLUDED.settings_json,
                    encrypted_secrets = EXCLUDED.encrypted_secrets,
                    secret_keys = EXCLUDED.secret_keys,
                    enabled = EXCLUDED.enabled,
                    updated_at = @Now
                RETURNING channel_id AS ChannelId,
                          account_id AS AccountId,
                          display_name AS DisplayName,
                          base_url AS BaseUrl,
                          settings_json::text AS SettingsJson,
                          secret_keys AS SecretKeys,
                          enabled AS Enabled,
                          updated_at AS UpdatedAt;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    ChannelId = channelId,
                    AccountId = accountId,
                    DisplayName = displayName,
                    BaseUrl = validatedUri.ToString(),
                    SettingsJson = settingsJson,
                    EncryptedSecrets = encryptedSecrets,
                    SecretKeys = secretKeys,
                    command.Enabled,
                    Now = now,
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return ToSummaryDto(saved);
    }

    public async Task<bool> DeleteAccountAsync(
        TenantId tenantId,
        string channelId,
        string accountId,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var affected = await conn.ExecuteAsync(
            new CommandDefinition(
                """
                DELETE FROM channel_accounts
                WHERE tenant_id = @TenantId
                  AND channel_id = @ChannelId
                  AND account_id = @AccountId;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    ChannelId = channelId.Trim().ToLowerInvariant(),
                    AccountId = accountId.Trim(),
                },
                cancellationToken: ct)).ConfigureAwait(false);

        return affected > 0;
    }

    public async ValueTask<ChannelAccountConfig> GetRequiredConfigAsync(
        TenantId tenantId,
        string channelId,
        string channelAccountId,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        var normalizedChannel = channelId.Trim().ToLowerInvariant();
        var normalizedAccount = channelAccountId.Trim();

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<AccountFullRow>(
            new CommandDefinition(
                """
                SELECT base_url AS BaseUrl,
                       settings_json::text AS SettingsJson,
                       encrypted_secrets AS EncryptedSecrets,
                       enabled AS Enabled
                FROM channel_accounts
                WHERE tenant_id = @TenantId
                  AND channel_id = @ChannelId
                  AND account_id = @AccountId;
                """,
                new { TenantId = tenantId.Value, ChannelId = normalizedChannel, AccountId = normalizedAccount },
                cancellationToken: ct)).ConfigureAwait(false);

        if (row is not null)
        {
            if (!row.Enabled)
            {
                throw new InvalidOperationException($"Channel account '{normalizedChannel}/{normalizedAccount}' is disabled.");
            }

            var settings = ParseSettings(row.SettingsJson);
            var secrets = DecryptSecrets(row.EncryptedSecrets);
            return new ChannelAccountConfig(
                tenantId,
                normalizedChannel,
                normalizedAccount,
                new Uri(row.BaseUrl, UriKind.Absolute),
                secrets.GetValueOrDefault("accessToken") ?? string.Empty,
                secrets.GetValueOrDefault("webhookSecret") ?? string.Empty,
                settings.Count > 0 ? settings : null,
                secrets.Count > 0 ? secrets : null);
        }

        // Fall back to structured configuration / user-secrets for local dev overrides.
        var section = configuration.GetSection($"ChannelAccounts:{tenantId.Value}:{normalizedChannel}:{normalizedAccount}");
        var baseUrlRaw = section["BaseUrl"];
        if (!string.IsNullOrWhiteSpace(baseUrlRaw) && Uri.TryCreate(baseUrlRaw, UriKind.Absolute, out var baseUrl))
        {
            var settingsSection = section.GetSection("Settings");
            var settings = settingsSection.GetChildren()
                .Where(c => c.Value is not null)
                .ToDictionary(c => c.Key, c => c.Value!, StringComparer.OrdinalIgnoreCase);

            return new ChannelAccountConfig(
                tenantId,
                normalizedChannel,
                normalizedAccount,
                baseUrl,
                section["AccessToken"] ?? string.Empty,
                section["WebhookSecret"] ?? string.Empty,
                settings.Count > 0 ? settings : null);
        }

        throw new InvalidOperationException(
            $"No store account configuration found for channel '{normalizedChannel}' (account '{normalizedAccount}'). Configure it on the Integrations page first.");
    }

    private Dictionary<string, string> DecryptSecrets(string? encrypted)
    {
        if (string.IsNullOrWhiteSpace(encrypted))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var json = _protector.Unprotect(encrypted);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
               ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> ParseSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
               ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static ChannelAccountSummaryDto ToSummaryDto(AccountSummaryRow row) =>
        new(
            row.ChannelId,
            row.AccountId,
            row.DisplayName,
            row.BaseUrl,
            ParseSettings(row.SettingsJson),
            row.SecretKeys ?? [],
            row.Enabled,
            new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc)));

    private sealed record AccountSummaryRow(
        string ChannelId,
        string AccountId,
        string DisplayName,
        string BaseUrl,
        string SettingsJson,
        string[]? SecretKeys,
        bool Enabled,
        DateTime UpdatedAt);

    private sealed record AccountFullRow(
        string BaseUrl,
        string SettingsJson,
        string EncryptedSecrets,
        bool Enabled);
}
