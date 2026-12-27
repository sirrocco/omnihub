using System.Collections.Concurrent;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;

namespace OmniHub.ConnectorWorker;

/// <summary>
/// Coalesces rapid StockChanged bursts per (TenantId, ChannelAccountId, ExternalListingId)
/// so flash sales collapse into a single latest-state outbound PushStockAsync call (ADR-004).
/// </summary>
public sealed class StockSyncCoalescer
{
    private readonly ConcurrentDictionary<string, PendingStockSync> _pending = new(StringComparer.Ordinal);

    public void Enqueue(TenantId tenantId, string channelAccountId, string externalListingId, long availableQty, long version)
    {
        var key = $"stock:{tenantId}:{channelAccountId}:{externalListingId}";
        _pending.AddOrUpdate(
            key,
            _ => new PendingStockSync(tenantId, channelAccountId, externalListingId, availableQty, version),
            (_, existing) => version >= existing.Version
                ? new PendingStockSync(tenantId, channelAccountId, externalListingId, availableQty, version)
                : existing);
    }

    public async Task<int> FlushAsync(IListingPublisher publisher, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(publisher);

        var flushed = 0;
        foreach (var key in _pending.Keys.ToArray())
        {
            if (_pending.TryRemove(key, out var item))
            {
                await publisher.PushStockAsync(
                    item.TenantId,
                    item.ChannelAccountId,
                    item.ExternalListingId,
                    item.AvailableQty,
                    ct).ConfigureAwait(false);
                flushed++;
            }
        }

        return flushed;
    }

    private sealed record PendingStockSync(
        TenantId TenantId,
        string ChannelAccountId,
        string ExternalListingId,
        long AvailableQty,
        long Version);
}
