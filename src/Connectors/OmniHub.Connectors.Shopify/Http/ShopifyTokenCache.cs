using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OmniHub.Connectors.Sdk;

namespace OmniHub.Connectors.Shopify;

/// <summary>
/// Caches per-tenant, per-store Shopify Admin API access tokens minted via the Dev Dashboard
/// <c>client_credentials</c> grant (24h lifetime), with automatic early refresh and legacy static token fallback.
/// </summary>
internal sealed partial class ShopifyTokenCache(
    IHttpClientFactory httpClientFactory,
    ILogger<ShopifyTokenCache> logger,
    TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan RefreshLeadTime = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, CachedToken> _tokens = new(StringComparer.Ordinal);

    public async Task<string> ResolveAccessTokenAsync(
        ChannelAccountConfig account,
        Uri baseUri,
        CancellationToken ct)
    {
        var clientId = account.Settings?.GetValueOrDefault("clientId")?.Trim();
        var clientSecret = account.Secrets?.GetValueOrDefault("clientSecret")?.Trim();

        // Support Shopify Dev Dashboard apps using Client ID + Client Secret (client_credentials grant).
        if (!string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret))
        {
            var cacheKey = $"{account.TenantId.Value}:{account.ChannelAccountId}:{clientId}";
            var now = _clock.GetUtcNow();

            if (_tokens.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now + RefreshLeadTime)
            {
                return cached.AccessToken;
            }

            var tokenUri = new Uri(baseUri, "/admin/oauth/access_token");
            var client = httpClientFactory.CreateClient(ShopifyConnectorRegistration.ReadClientName);

            using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                }),
            };

            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var errorSummary = await ReadSafeShopifyErrorAsync(response, ct).ConfigureAwait(false);
                LogTokenExchangeFailed(logger, account.TenantId, account.ChannelAccountId, baseUri.Host, status, errorSummary);

                throw new ConnectorOperationException(
                    BuildActionableAuthError(status, errorSummary),
                    status);
            }

            var tokenResponse = await response.Content
                .ReadFromJsonAsync(ShopifyJsonContext.Default.ShopifyOAuthTokenResponse, ct)
                .ConfigureAwait(false);

            if (tokenResponse is null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new ConnectorOperationException("Shopify token exchange returned an empty access token.");
            }

            var lifetime = TimeSpan.FromSeconds(tokenResponse.ExpiresIn is > 60 ? tokenResponse.ExpiresIn.Value : 86400);
            _tokens[cacheKey] = new CachedToken(tokenResponse.AccessToken, now + lifetime);
            return tokenResponse.AccessToken;
        }

        // Fallback to legacy static Admin API access token (shpat_...).
        if (!string.IsNullOrWhiteSpace(account.AccessToken))
        {
            return account.AccessToken.Trim();
        }

        throw new ConnectorOperationException(
            "Shopify store account requires either Client ID + Client Secret or a static Admin API access token.");
    }

    internal static async Task<string> ReadSafeShopifyErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return $"HTTP {(int)response.StatusCode}";
            }

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var err = root.TryGetProperty("error", out var e) ? e.ToString() : null;
                var desc = root.TryGetProperty("error_description", out var d) ? d.ToString() : null;
                var errs = root.TryGetProperty("errors", out var es) ? es.ToString() : null;

                var combined = string.Join(": ", new[] { err, desc, errs }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrWhiteSpace(combined))
                {
                    return SanitizeSnippet(combined);
                }
            }

            return SanitizeSnippet(raw);
        }
        catch
        {
            return $"HTTP {(int)response.StatusCode}";
        }
    }

    private static string BuildActionableAuthError(int statusCode, string errorSummary)
    {
        if (errorSummary.Contains("app_not_installed", StringComparison.OrdinalIgnoreCase))
        {
            return "Shopify rejected token exchange (app_not_installed): release and install the app on this store in Shopify Dev Dashboard.";
        }

        if (errorSummary.Contains("invalid_client", StringComparison.OrdinalIgnoreCase))
        {
            return "Shopify rejected token exchange (invalid_client): check your Client ID and Client Secret.";
        }

        return $"Shopify authentication failed (HTTP {statusCode}): {errorSummary}";
    }

    private static string SanitizeSnippet(string input)
    {
        var trimmed = input.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (trimmed.Contains("shpat_", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("shpss_", StringComparison.OrdinalIgnoreCase))
        {
            return "[REDACTED UPSTREAM PAYLOAD]";
        }

        return trimmed.Length > 240 ? trimmed[..240] + "..." : trimmed;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Shopify client_credentials token exchange failed for TenantId={TenantId} AccountId={AccountId} Host={Host} Status={StatusCode} Error={ErrorSummary}")]
    private static partial void LogTokenExchangeFailed(
        ILogger logger,
        OmniHub.Platform.Abstractions.TenantId tenantId,
        string accountId,
        string host,
        int statusCode,
        string errorSummary);

    private sealed record CachedToken(string AccessToken, DateTimeOffset ExpiresAt);
}
