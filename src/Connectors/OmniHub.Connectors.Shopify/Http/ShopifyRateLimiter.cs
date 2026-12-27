using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Shopify;

internal readonly record struct ShopifyTenantKey(TenantId TenantId, string ChannelAccountId);

internal sealed class ShopifyRateLimiter : IAsyncDisposable
{
    private readonly PartitionedRateLimiter<ShopifyTenantKey> _limiter;

    public ShopifyRateLimiter(IOptions<ShopifyOptions> options)
    {
        var opts = options.Value;
        _limiter = PartitionedRateLimiter.Create<ShopifyTenantKey, ShopifyTenantKey>(key =>
            RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = Math.Max(1, opts.RateLimitPermitLimit),
                TokensPerPeriod = Math.Max(1, opts.RateLimitTokensPerPeriod),
                ReplenishmentPeriod = TimeSpan.FromSeconds(Math.Max(1, opts.RateLimitReplenishmentSeconds)),
                AutoReplenishment = true,
                QueueLimit = 0,
            }));
    }

    public ValueTask<RateLimitLease> AcquireAsync(TenantId tenantId, string channelAccountId, CancellationToken ct) =>
        _limiter.AcquireAsync(new ShopifyTenantKey(tenantId, channelAccountId), permitCount: 1, ct);

    public ValueTask DisposeAsync() => _limiter.DisposeAsync();
}
