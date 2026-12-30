using Dapper;
using OmniHub.Inventory.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Inventory.Module;

internal sealed class OutboxRelayStore(
    ITenantDbRouter dbRouter,
    TimeProvider timeProvider) : IOutboxRelayStore
{
    public async Task<IReadOnlyList<OutboxEventRecord>> FetchUnpublishedAsync(
        string cellId,
        int batchSize = 100,
        CancellationToken ct = default)
    {
        var clampedBatch = Math.Clamp(batchSize, 1, 500);
        await using var conn = await dbRouter.OpenCellConnectionAsync(cellId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<OutboxRow>(
            new CommandDefinition(
                """
                SELECT seq_id AS SeqId,
                       event_id AS EventId,
                       tenant_id AS TenantId,
                       aggregate_type AS AggregateType,
                       aggregate_id AS AggregateId,
                       event_type AS EventType,
                       coalesce_key AS CoalesceKey,
                       payload::text AS PayloadJson,
                       created_at AS CreatedAt,
                       actor_type AS ActorType,
                       actor_id AS ActorId,
                       correlation_id AS CorrelationId,
                       causation_id AS CausationId
                FROM outbox_events
                WHERE published_at IS NULL
                ORDER BY seq_id ASC
                LIMIT @BatchSize;
                """,
                new { BatchSize = clampedBatch },
                cancellationToken: ct)).ConfigureAwait(false);

        return rows.Select(r => new OutboxEventRecord(
            r.SeqId,
            r.EventId,
            new TenantId(r.TenantId),
            r.AggregateType,
            r.AggregateId,
            r.EventType,
            r.CoalesceKey,
            r.PayloadJson,
            new DateTimeOffset(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)),
            r.ActorType,
            r.ActorId,
            r.CorrelationId,
            r.CausationId)).ToArray();
    }

    public async Task MarkPublishedAsync(string cellId, IReadOnlyList<long> seqIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(seqIds);
        if (seqIds.Count == 0)
        {
            return;
        }

        await using var conn = await dbRouter.OpenCellConnectionAsync(cellId, ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE outbox_events
                SET published_at = @Now
                WHERE seq_id = ANY(@SeqIds)
                  AND published_at IS NULL;
                """,
                new { SeqIds = seqIds.Distinct().ToArray(), Now = timeProvider.GetUtcNow() },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    private sealed record OutboxRow(
        long SeqId,
        Guid EventId,
        Guid TenantId,
        string AggregateType,
        Guid AggregateId,
        string EventType,
        string? CoalesceKey,
        string PayloadJson,
        DateTime CreatedAt,
        string ActorType,
        Guid? ActorId,
        string? CorrelationId,
        string? CausationId);
}
