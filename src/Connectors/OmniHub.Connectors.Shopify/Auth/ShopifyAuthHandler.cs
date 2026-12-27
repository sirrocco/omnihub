using Microsoft.Extensions.Options;

namespace OmniHub.Connectors.Shopify;

internal sealed class ShopifyAuthHandler(IOptions<ShopifyOptions> options) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var token = options.Value.AccessToken;
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Remove("X-Shopify-Access-Token");
            request.Headers.Add("X-Shopify-Access-Token", token);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
