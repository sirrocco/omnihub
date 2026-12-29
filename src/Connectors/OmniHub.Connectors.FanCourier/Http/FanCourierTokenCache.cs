using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using OmniHub.Connectors.Sdk;

namespace OmniHub.Connectors.FanCourier.Http;

internal sealed class FanCourierTokenCache(
    IHttpClientFactory httpClientFactory,
    TimeProvider timeProvider)
{
    private sealed record CachedToken(string Token, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, CachedToken> _tokens = new(StringComparer.Ordinal);

    public async Task<string?> GetTokenAsync(ChannelAccountConfig account, Uri baseUri, CancellationToken ct)
    {
        var cacheKey = $"{account.TenantId}:{account.ChannelAccountId}";
        var now = timeProvider.GetUtcNow();

        if (_tokens.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now.AddMinutes(5))
        {
            return cached.Token;
        }

        var username = Mapping.FanCourierMapper.GetSetting(account, "username");
        var password = Mapping.FanCourierMapper.GetSecretOrSetting(account, "password");
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        var client = httpClientFactory.CreateClient(FanCourierConnectorRegistration.ReadClientName);
        var loginUri = new Uri(baseUri, "/login");

        using var req = new HttpRequestMessage(HttpMethod.Post, loginUri)
        {
            Content = JsonContent.Create(
                new FanCourierLoginRequest(username, password),
                FanCourierJsonContext.Default.FanCourierLoginRequest),
        };

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await resp.Content.ReadFromJsonAsync(
            FanCourierJsonContext.Default.FanCourierLoginResponse, ct).ConfigureAwait(false);

        var token = body?.Data?.Token;
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var expiresAt = DateTimeOffset.TryParse(
            body?.Data?.ExpiresAt,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : now.AddHours(20);

        _tokens[cacheKey] = new CachedToken(token, expiresAt);
        return token;
    }

    public void Invalidate(ChannelAccountConfig account) =>
        _tokens.TryRemove($"{account.TenantId}:{account.ChannelAccountId}", out _);
}
