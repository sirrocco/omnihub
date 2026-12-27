using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Sandbox;

internal readonly record struct TenantChannelKey(TenantId TenantId, string ChannelAccountId);

internal sealed class SandboxRateLimiter : IAsyncDisposable
{
    private readonly PartitionedRateLimiter<TenantChannelKey> _limiter;

    public SandboxRateLimiter(IOptions<SandboxOptions> options)
    {
        var opts = options.Value;
        _limiter = PartitionedRateLimiter.Create<TenantChannelKey, TenantChannelKey>(key =>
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
        _limiter.AcquireAsync(new TenantChannelKey(tenantId, channelAccountId), permitCount: 1, ct);

    public ValueTask DisposeAsync() => _limiter.DisposeAsync();
}
