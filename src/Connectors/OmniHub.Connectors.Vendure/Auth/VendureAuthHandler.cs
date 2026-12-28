using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Vendure;

internal sealed record VendureAccountCredentials(
    TenantId TenantId,
    string ChannelAccountId,
    Uri AdminApiUri,
    string Username,
    string Password,
    string WebhookSecret)
{
    public string CacheKey => $"{TenantId}:{ChannelAccountId}:{AdminApiUri}";
}

internal sealed class VendureTokenCache : IDisposable
{
    private readonly ConcurrentDictionary<string, CacheSlot> _slots = new(StringComparer.Ordinal);

    public async Task<string> GetOrLoginAsync(
        string cacheKey,
        Func<CancellationToken, Task<string>> loginFunc,
        bool forceRefresh,
        CancellationToken ct)
    {
        var slot = _slots.GetOrAdd(cacheKey, _ => new CacheSlot());

        if (!forceRefresh)
        {
            var existing = Volatile.Read(ref slot.BearerToken);
            if (!string.IsNullOrEmpty(existing))
            {
                return existing;
            }
        }

        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh)
            {
                var existing = Volatile.Read(ref slot.BearerToken);
                if (!string.IsNullOrEmpty(existing))
                {
                    return existing;
                }
            }

            var token = await loginFunc(ct).ConfigureAwait(false);
            Volatile.Write(ref slot.BearerToken, token);
            return token;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public void Clear(string cacheKey)
    {
        if (_slots.TryGetValue(cacheKey, out var slot))
        {
            Volatile.Write(ref slot.BearerToken, null);
        }
    }

    public void Dispose()
    {
        foreach (var slot in _slots.Values)
        {
            slot.Dispose();
        }
    }

    private sealed class CacheSlot : IDisposable
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public string? BearerToken;

        public void Dispose() => Gate.Dispose();
    }
}

internal sealed class VendureAuthHandler(VendureTokenCache tokenCache) : DelegatingHandler
{
    internal static readonly HttpRequestOptionsKey<VendureAccountCredentials> AccountCredentialsKey =
        new("OmniHub.Vendure.AccountCredentials");

    private const string LoginMutation =
        """
        mutation Login($username: String!, $password: String!) {
          login(username: $username, password: $password) {
            ... on CurrentUser { id identifier }
          }
        }
        """;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (!request.Options.TryGetValue(AccountCredentialsKey, out var creds) ||
            string.IsNullOrWhiteSpace(creds.Username) ||
            string.IsNullOrWhiteSpace(creds.Password))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var token = await tokenCache.GetOrLoginAsync(
            creds.CacheKey,
            ct => LoginAsync(creds.AdminApiUri, creds.Username, creds.Password, ct),
            forceRefresh: false,
            cancellationToken).ConfigureAwait(false);

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            tokenCache.Clear(creds.CacheKey);

            var refreshed = await tokenCache.GetOrLoginAsync(
                creds.CacheKey,
                ct => LoginAsync(creds.AdminApiUri, creds.Username, creds.Password, ct),
                forceRefresh: true,
                cancellationToken).ConfigureAwait(false);

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshed);
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private async Task<string> LoginAsync(Uri endpointUri, string username, string password, CancellationToken ct)
    {
        using var loginRequest = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = JsonContent.Create(
                new VendureGraphQlRequest(LoginMutation, new Dictionary<string, object?>
                {
                    ["username"] = username,
                    ["password"] = password,
                }),
                VendureJsonContext.Default.VendureGraphQlRequest),
        };

        using var loginResponse = await base.SendAsync(loginRequest, ct).ConfigureAwait(false);
        loginResponse.EnsureSuccessStatusCode();

        if (!loginResponse.Headers.TryGetValues("vendure-auth-token", out var values))
        {
            throw new InvalidOperationException("Vendure Admin API login did not return a 'vendure-auth-token' header.");
        }

        var token = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Vendure Admin API returned an empty 'vendure-auth-token' header.");
        }

        return token;
    }
}
