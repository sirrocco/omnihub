using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.FanCourier.Http;

internal readonly record struct TenantAccountKey(TenantId TenantId, string ChannelAccountId);

internal sealed class FanCourierRateLimiter(IOptions<FanCourierOptions> options) : IAsyncDisposable
{
    private readonly FanCourierOptions _opts = options.Value;
    private readonly PartitionedRateLimiter<TenantAccountKey> _limiter =
        PartitionedRateLimiter.Create<TenantAccountKey, TenantAccountKey>(key =>
            RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = Math.Max(1, options.Value.TokenBucketLimit),
                TokensPerPeriod = Math.Max(1, options.Value.TokensPerPeriod),
                ReplenishmentPeriod = TimeSpan.FromSeconds(Math.Max(1, options.Value.ReplenishmentPeriodSeconds)),
                AutoReplenishment = true,
                QueueLimit = 0,
            }));

    public ValueTask<RateLimitLease> AcquireAsync(TenantId tenantId, string channelAccountId, CancellationToken ct) =>
        _limiter.AcquireAsync(new TenantAccountKey(tenantId, channelAccountId), 1, ct);

    public ValueTask DisposeAsync() => _limiter.DisposeAsync();
}
