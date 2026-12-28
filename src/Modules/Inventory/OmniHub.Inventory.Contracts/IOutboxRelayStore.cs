using OmniHub.Platform.Abstractions;

namespace OmniHub.Inventory.Contracts;

public sealed record OutboxEventRecord(
    long SeqId,
    Guid EventId,
    TenantId TenantId,
    string AggregateType,
    Guid AggregateId,
    string EventType,
    string? CoalesceKey,
    string PayloadJson,
    DateTimeOffset CreatedAt);

public interface IOutboxRelayStore
{
    Task<IReadOnlyList<OutboxEventRecord>> FetchUnpublishedAsync(string cellId, int batchSize = 100, CancellationToken ct = default);
    Task MarkPublishedAsync(string cellId, IReadOnlyList<long> seqIds, CancellationToken ct = default);
}
