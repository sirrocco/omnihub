using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace OmniHub.Connectors.Vendure;

internal sealed class VendureTokenCache : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _bearerToken;

    public string? CurrentToken => Volatile.Read(ref _bearerToken);

    public void Clear() => Volatile.Write(ref _bearerToken, null);

    public async Task<string> GetOrLoginAsync(
        Func<CancellationToken, Task<string>> loginFunc,
        bool forceRefresh,
        CancellationToken ct)
    {
        if (!forceRefresh)
        {
            var existing = Volatile.Read(ref _bearerToken);
            if (!string.IsNullOrEmpty(existing))
            {
                return existing;
            }
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh)
            {
                var existing = Volatile.Read(ref _bearerToken);
                if (!string.IsNullOrEmpty(existing))
                {
                    return existing;
                }
            }

            var token = await loginFunc(ct).ConfigureAwait(false);
            Volatile.Write(ref _bearerToken, token);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}

internal sealed class VendureAuthHandler(
    VendureTokenCache tokenCache,
    IOptions<VendureOptions> options) : DelegatingHandler
{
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
        var opts = options.Value;
        if (string.IsNullOrWhiteSpace(opts.AdminUsername) || string.IsNullOrWhiteSpace(opts.AdminPassword))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var token = await tokenCache.GetOrLoginAsync(
            ct => LoginAsync(request.RequestUri!, opts.AdminUsername, opts.AdminPassword, ct),
            forceRefresh: false,
            cancellationToken).ConfigureAwait(false);

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            tokenCache.Clear();

            var refreshed = await tokenCache.GetOrLoginAsync(
                ct => LoginAsync(request.RequestUri!, opts.AdminUsername, opts.AdminPassword, ct),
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
