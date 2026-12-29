using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using OmniHub.Integrations.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Integrations.Module;

internal sealed class PostgresChannelAccountStore(
    ITenantDbRouter dbRouter,
    IDataProtectionProvider dataProtectionProvider,
    IConfiguration configuration,
    TimeProvider timeProvider) : IChannelAccountStore
{
    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector("OmniHub.ChannelAccounts.Secrets.v1");

    private static readonly IReadOnlyList<ChannelDescriptorDto> BuiltInChannels =
    [
        new(
            "shopify",
            "Shopify Admin API (REST + Webhooks)",
            "Webstore",
            SupportsListingSync: true,
            ConfigFields:
            [
                new("baseUrl", "Store URL", "url", Required: true,
                    Placeholder: "https://your-store.myshopify.com",
                    HelpText: "Your permanent .myshopify.com URL (from Settings -> Domains)."),
                new("clientId", "Client ID (Dev Dashboard App)", "text", Required: false,
                    Placeholder: "32-character Client ID",
                    HelpText: "Used with Client Secret to automatically fetch and refresh 24h access tokens."),
                new("clientSecret", "Client Secret (Dev Dashboard App)", "secret", Required: false,
                    Placeholder: "shpss_...",
                    HelpText: "Exchanged via client_credentials grant; encrypted at rest."),
                new("accessToken", "Static Admin API Token (Legacy)", "secret", Required: false,
                    Placeholder: "shpat_...",
                    HelpText: "Optional: only needed if using a legacy static token instead of Client ID + Secret."),
                new("webhookSecret", "Webhook Signing Secret", "secret", Required: false,
                    Placeholder: "Signing key from Settings -> Notifications -> Webhooks",
                    HelpText: "Used to verify X-Shopify-Hmac-Sha256 on inbound webhooks."),
                new("locationId", "Inventory Location ID", "number", Required: false,
                    Placeholder: "e.g. 68492019283",
                    HelpText: "Required only in Live Mode when pushing stock back to Shopify."),
                new("currency", "Store Currency", "select", Required: false,
                    Options: ["USD", "EUR", "GBP", "RON", "PLN"]),
                new("stockSyncMode", "Stock Sync Direction", "select", Required: false,
                    HelpText: "PushToChannel = OmniHub is Stock Master (default). PullFromChannel = Shopify is Stock Master (ingests inventory_levels/update and skips pushing back). Disabled = no automated stock sync.",
                    Options: ["PushToChannel", "PullFromChannel", "Disabled"]),
            ]),
        new(
            "vendure",
            "Vendure Webstore (GraphQL)",
            "Webstore",
            SupportsListingSync: true,
            ConfigFields:
            [
                new("baseUrl", "Admin GraphQL API URL", "url", Required: true,
                    Placeholder: "http://localhost:3000/admin-api",
                    HelpText: "Full URL to your Vendure /admin-api endpoint."),
                new("adminUsername", "Admin Username", "text", Required: true,
                    Placeholder: "superadmin"),
                new("adminPassword", "Admin Password", "secret", Required: true,
                    Placeholder: "••••••••"),
                new("webhookSecret", "Webhook HMAC Secret", "secret", Required: false,
                    Placeholder: "vendure-webhook-secret"),
                new("stockSyncMode", "Stock Sync Direction", "select", Required: false,
                    HelpText: "PushToChannel = OmniHub is Stock Master (default). PullFromChannel = Vendure is Stock Master. Disabled = no automated stock sync.",
                    Options: ["PushToChannel", "PullFromChannel", "Disabled"]),
            ]),
        new(
            "fancourier",
            "FAN Courier (Romania)",
            "Courier",
            SupportsListingSync: false,
            ConfigFields:
            [
                new("baseUrl", "API Base URL", "url", Required: true,
                    Placeholder: "https://api.fancourier.ro",
                    HelpText: "FAN Courier SelfAWB API v2 endpoint."),
                new("clientId", "Client ID", "number", Required: true,
                    Placeholder: "e.g. 7032158",
                    HelpText: "Your FAN Courier contract Client ID."),
                new("username", "API Username", "text", Required: true,
                    Placeholder: "selfawb_user"),
                new("password", "API Password", "secret", Required: true,
                    Placeholder: "••••••••"),
                new("senderName", "Default Sender / Company", "text", Required: false,
                    Placeholder: "Acme Warehouse SRL"),
                new("senderPhone", "Default Sender Phone", "text", Required: false,
                    Placeholder: "0722000000"),
                new("senderCounty", "Default Sender County (Județ)", "text", Required: false,
                    Placeholder: "Bucuresti"),
                new("senderCity", "Default Sender Locality", "text", Required: false,
                    Placeholder: "Bucuresti"),
                new("senderStreet", "Default Sender Street", "text", Required: false,
                    Placeholder: "Str. Exemplu 10"),
                new("iban", "Cont Colector (COD) IBAN", "secret", Required: false,
                    Placeholder: "RO49AAAA1B31007593840000",
                    HelpText: "Required when shipping Cash on Delivery (Cont Colector / FANbox Cont Colector)."),
            ]),
        new(
            "sandbox",
            "Sandbox Carrier (Local Test)",
            "Courier",
            SupportsListingSync: false,
            ConfigFields:
            [
                new("baseUrl", "Sandbox Base URL", "url", Required: false,
                    Placeholder: "https://sandbox.omnihub.local",
                    HelpText: "Simulated carrier for local testing & Shadow Mode."),
            ]),
    ];

    public IReadOnlyList<ChannelDescriptorDto> ListChannelDescriptors() => BuiltInChannels;

    public ChannelDescriptorDto? FindChannelDescriptor(string channelId) =>
        BuiltInChannels.FirstOrDefault(d =>
            string.Equals(d.ChannelId, channelId.Trim(), StringComparison.OrdinalIgnoreCase));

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

    public async Task<ChannelAccountSummaryDto> CreateAccountAsync(
        CreateChannelAccountCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        var channelId = command.ChannelId.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(channelId))
        {
            throw new ArgumentException("ChannelId is required.");
        }

        if (string.IsNullOrWhiteSpace(command.DisplayName))
        {
            throw new ArgumentException("DisplayName is required to generate a store account slug.");
        }

        var displayName = command.DisplayName.Trim();
        var baseSlug = GenerateSlug(displayName, channelId);

        var allowLocal = configuration.GetValue("Connectors:AllowLocalEndpoints", false) ||
                         configuration.GetValue($"Connectors:{channelId}:AllowLocalEndpoints", false);
        var validatedUri = OutboundUrlValidator.ValidateAndParse(command.BaseUrl, allowLocal);

        var cleanSettings = command.Settings
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);

        var cleanSecrets = command.Secrets
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);

        var settingsJson = JsonSerializer.Serialize(cleanSettings);
        var encryptedSecrets = cleanSecrets.Count > 0
            ? _protector.Protect(JsonSerializer.Serialize(cleanSecrets))
            : string.Empty;
        var secretKeys = cleanSecrets.Keys.Order(StringComparer.Ordinal).ToArray();
        var now = timeProvider.GetUtcNow();

        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        var existingSlugs = (await tx.Connection.QueryAsync<string>(
            new CommandDefinition(
                """
                SELECT account_id
                FROM channel_accounts
                WHERE tenant_id = @TenantId
                  AND channel_id = @ChannelId
                  AND (account_id = @BaseSlug OR account_id LIKE @SlugPrefix);
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    ChannelId = channelId,
                    BaseSlug = baseSlug,
                    SlugPrefix = $"{baseSlug}-%",
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);

        var suffix = 1;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var candidate = suffix == 1 ? baseSlug : $"{baseSlug}-{suffix}";
            while (existingSlugs.Contains(candidate))
            {
                suffix++;
                candidate = $"{baseSlug}-{suffix}";
            }

            var inserted = await tx.Connection.QuerySingleOrDefaultAsync<AccountSummaryRow>(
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
                    ON CONFLICT (tenant_id, channel_id, account_id) DO NOTHING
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
                        AccountId = candidate,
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

            if (inserted is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return ToSummaryDto(inserted);
            }

            existingSlugs.Add(candidate);
            suffix++;
        }

        throw new InvalidOperationException("Unable to allocate a unique store account slug for this tenant.");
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

        var mergedSecrets = DecryptSecrets(existingEncrypted, ignoreUnreadable: true);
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

    public async Task<ResolvedChannelAccountDto> GetResolvedAccountAsync(
        TenantId tenantId,
        string channelId,
        string accountId,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        var normalizedChannel = channelId.Trim().ToLowerInvariant();
        var normalizedAccount = accountId.Trim();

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
            return new ResolvedChannelAccountDto(
                tenantId,
                normalizedChannel,
                normalizedAccount,
                row.BaseUrl,
                secrets.GetValueOrDefault("accessToken") ?? string.Empty,
                secrets.GetValueOrDefault("webhookSecret") ?? string.Empty,
                settings,
                secrets);
        }

        // Fall back to structured configuration / user-secrets for local dev overrides.
        var section = configuration.GetSection($"ChannelAccounts:{tenantId.Value}:{normalizedChannel}:{normalizedAccount}");
        var baseUrlRaw = section["BaseUrl"];
        if (!string.IsNullOrWhiteSpace(baseUrlRaw) && Uri.TryCreate(baseUrlRaw, UriKind.Absolute, out _))
        {
            var settingsSection = section.GetSection("Settings");
            var settings = settingsSection.GetChildren()
                .Where(c => c.Value is not null)
                .ToDictionary(c => c.Key, c => c.Value!, StringComparer.OrdinalIgnoreCase);

            var secretsSection = section.GetSection("Secrets");
            var secrets = secretsSection.GetChildren()
                .Where(c => c.Value is not null)
                .ToDictionary(c => c.Key, c => c.Value!, StringComparer.OrdinalIgnoreCase);

            return new ResolvedChannelAccountDto(
                tenantId,
                normalizedChannel,
                normalizedAccount,
                baseUrlRaw,
                section["AccessToken"] ?? secrets.GetValueOrDefault("accessToken") ?? string.Empty,
                section["WebhookSecret"] ?? secrets.GetValueOrDefault("webhookSecret") ?? string.Empty,
                settings,
                secrets);
        }

        throw new InvalidOperationException(
            $"No store account configuration found for channel '{normalizedChannel}' (account '{normalizedAccount}'). Configure it on the Integrations page first.");
    }

    private static string GenerateSlug(string displayName, string fallback)
    {
        var chars = new List<char>(displayName.Length);
        var lastWasDash = false;

        foreach (var ch in displayName.ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                chars.Add(ch);
                lastWasDash = false;
            }
            else if (!lastWasDash && chars.Count > 0)
            {
                chars.Add('-');
                lastWasDash = true;
            }

            if (chars.Count >= 40)
            {
                break;
            }
        }

        var slug = new string(chars.ToArray()).Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? fallback : slug;
    }

    private Dictionary<string, string> DecryptSecrets(string? encrypted, bool ignoreUnreadable = false)
    {
        if (string.IsNullOrWhiteSpace(encrypted))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var json = _protector.Unprotect(encrypted);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                   ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (CryptographicException) when (ignoreUnreadable)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                "Saved credentials could not be decrypted because the DataProtection key ring changed. Please edit and re-save credentials on the Integrations page.",
                ex);
        }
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

    private sealed class AccountSummaryRow
    {
        public string ChannelId { get; set; } = string.Empty;
        public string AccountId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = string.Empty;
        public string SettingsJson { get; set; } = "{}";
        public string[]? SecretKeys { get; set; }
        public bool Enabled { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    private sealed record AccountFullRow(
        string BaseUrl,
        string SettingsJson,
        string EncryptedSecrets,
        bool Enabled);
}
