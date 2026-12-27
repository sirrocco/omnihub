using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Vendure;

internal readonly record struct VendureTenantKey(TenantId TenantId, string ChannelAccountId);

internal sealed class VendureRateLimiter : IAsyncDisposable
{
    private readonly PartitionedRateLimiter<VendureTenantKey> _limiter;

    public VendureRateLimiter(IOptions<VendureOptions> options)
    {
        var opts = options.Value;
        _limiter = PartitionedRateLimiter.Create<VendureTenantKey, VendureTenantKey>(key =>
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
        _limiter.AcquireAsync(new VendureTenantKey(tenantId, channelAccountId), permitCount: 1, ct);

    public ValueTask DisposeAsync() => _limiter.DisposeAsync();
}
