using System.Collections.Concurrent;
using System.Net.Http.Json;
using OmniHub.Connectors.Sdk;

namespace OmniHub.Connectors.Shopify;

/// <summary>
/// Caches per-tenant, per-store Shopify Admin API access tokens minted via the Dev Dashboard
/// <c>client_credentials</c> grant (24h lifetime), with automatic early refresh and legacy static token fallback.
/// </summary>
internal sealed class ShopifyTokenCache(
    IHttpClientFactory httpClientFactory,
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
                throw new UnauthorizedAccessException(
                    $"Shopify client_credentials token exchange failed with status {(int)response.StatusCode}.");
            }

            var tokenResponse = await response.Content
                .ReadFromJsonAsync(ShopifyJsonContext.Default.ShopifyOAuthTokenResponse, ct)
                .ConfigureAwait(false);

            if (tokenResponse is null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new UnauthorizedAccessException("Shopify token exchange returned an empty access token.");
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

        throw new UnauthorizedAccessException(
            "Shopify store account requires either Client ID + Client Secret or a static Admin API access token.");
    }

    private sealed record CachedToken(string AccessToken, DateTimeOffset ExpiresAt);
}
