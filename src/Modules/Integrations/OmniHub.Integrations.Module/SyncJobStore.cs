using System.Text.Json;
using Dapper;
using OmniHub.Integrations.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Integrations.Module;

internal sealed class PostgresSyncJobStore(
    ITenantDbRouter dbRouter,
    TimeProvider timeProvider) : ISyncJobStore
{
    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.Ordinal)
    {
        "Pending", "Running", "Completed", "Failed",
    };

    public async Task<SyncJobSnapshotDto> EnqueueListingSyncAsync(
        EnqueueListingSyncCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        var jobId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();

        await using var conn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false);
        var row = await conn.QuerySingleAsync<SyncJobRow>(
            new CommandDefinition(
                """
                INSERT INTO integration_sync_jobs (
                    job_id, tenant_id, channel_id, account_id, job_type, status,
                    create_missing_skus, import_initial_stock, retry_unmapped_orders,
                    warehouse_id, bin_id, started_at, updated_at
                )
                VALUES (
                    @JobId, @TenantId, @ChannelId, @AccountId, 'LISTING_SYNC', 'Pending',
                    @CreateMissingSkus, @ImportInitialStock, @RetryUnmappedOrders,
                    @WarehouseId, @BinId, @Now, @Now
                )
                RETURNING job_id AS JobId, channel_id AS ChannelId, account_id AS AccountId,
                          job_type AS JobType, status AS Status, pages_processed AS PagesProcessed,
                          fetched_count AS FetchedCount, linked_count AS LinkedCount,
                          created_skus_count AS CreatedSkusCount, stock_seeded_count AS StockSeededCount,
                          unmatched_count AS UnmatchedCount, retried_orders_count AS RetriedOrdersCount,
                          allocated_orders_count AS AllocatedOrdersCount, error_message AS ErrorMessage,
                          unmatched_listings_json::text AS UnmatchedListingsJson,
                          started_at AS StartedAt, completed_at AS CompletedAt;
                """,
                new
                {
                    JobId = jobId,
                    TenantId = command.TenantId.Value,
                    ChannelId = command.ChannelId.Trim().ToLowerInvariant(),
                    AccountId = command.AccountId.Trim(),
                    command.CreateMissingSkus,
                    command.ImportInitialStock,
                    command.RetryUnmappedOrders,
                    command.WarehouseId,
                    command.BinId,
                    Now = now,
                },
                cancellationToken: ct)).ConfigureAwait(false);

        return MapSnapshot(row);
    }

    public async Task<SyncJobSnapshotDto> EnqueueOrderSyncAsync(
        EnqueueOrderSyncCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        var jobId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();

        await using var conn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false);
        var row = await conn.QuerySingleAsync<SyncJobRow>(
            new CommandDefinition(
                """
                INSERT INTO integration_sync_jobs (
                    job_id, tenant_id, channel_id, account_id, job_type, status,
                    warehouse_id, bin_id, since_iso, started_at, updated_at
                )
                VALUES (
                    @JobId, @TenantId, @ChannelId, @AccountId, 'ORDER_SYNC', 'Pending',
                    @WarehouseId, @BinId, @SinceIso, @Now, @Now
                )
                RETURNING job_id AS JobId, channel_id AS ChannelId, account_id AS AccountId,
                          job_type AS JobType, status AS Status, pages_processed AS PagesProcessed,
                          fetched_count AS FetchedCount, linked_count AS LinkedCount,
                          created_skus_count AS CreatedSkusCount, stock_seeded_count AS StockSeededCount,
                          unmatched_count AS UnmatchedCount, retried_orders_count AS RetriedOrdersCount,
                          allocated_orders_count AS AllocatedOrdersCount, error_message AS ErrorMessage,
                          unmatched_listings_json::text AS UnmatchedListingsJson,
                          started_at AS StartedAt, completed_at AS CompletedAt;
                """,
                new
                {
                    JobId = jobId,
                    TenantId = command.TenantId.Value,
                    ChannelId = command.ChannelId.Trim().ToLowerInvariant(),
                    AccountId = command.AccountId.Trim(),
                    command.WarehouseId,
                    BinId = command.WarehouseId,
                    SinceIso = string.IsNullOrWhiteSpace(command.SinceIso) ? null : command.SinceIso.Trim(),
                    Now = now,
                },
                cancellationToken: ct)).ConfigureAwait(false);

        return MapSnapshot(row);
    }

    public async Task<SyncJobSnapshotDto?> GetJobAsync(TenantId tenantId, Guid jobId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<SyncJobRow>(
            new CommandDefinition(
                """
                SELECT job_id AS JobId, channel_id AS ChannelId, account_id AS AccountId,
                       job_type AS JobType, status AS Status, pages_processed AS PagesProcessed,
                       fetched_count AS FetchedCount, linked_count AS LinkedCount,
                       created_skus_count AS CreatedSkusCount, stock_seeded_count AS StockSeededCount,
                       unmatched_count AS UnmatchedCount, retried_orders_count AS RetriedOrdersCount,
                       allocated_orders_count AS AllocatedOrdersCount, error_message AS ErrorMessage,
                       unmatched_listings_json::text AS UnmatchedListingsJson,
                       started_at AS StartedAt, completed_at AS CompletedAt
                FROM integration_sync_jobs
                WHERE tenant_id = @TenantId AND job_id = @JobId;
                """,
                new { TenantId = tenantId.Value, JobId = jobId },
                cancellationToken: ct)).ConfigureAwait(false);

        return row is null ? null : MapSnapshot(row);
    }

    public async Task<ClaimedSyncJobDto?> ClaimNextPendingJobAsync(string cellId, CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginCellTransactionAsync(cellId, ct).ConfigureAwait(false);

        var row = await tx.Connection.QuerySingleOrDefaultAsync<ClaimedJobRow>(
            new CommandDefinition(
                """
                WITH next_job AS (
                    SELECT tenant_id, job_id
                    FROM integration_sync_jobs
                    WHERE status = 'Pending'
                    ORDER BY started_at ASC
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED
                )
                UPDATE integration_sync_jobs j
                SET status = 'Running',
                    updated_at = @Now
                FROM next_job
                WHERE j.tenant_id = next_job.tenant_id
                  AND j.job_id = next_job.job_id
                RETURNING j.job_id AS JobId, j.tenant_id AS TenantId, j.channel_id AS ChannelId,
                          j.account_id AS AccountId, j.job_type AS JobType,
                          j.create_missing_skus AS CreateMissingSkus,
                          j.import_initial_stock AS ImportInitialStock,
                          j.retry_unmapped_orders AS RetryUnmappedOrders,
                          j.warehouse_id AS WarehouseId, j.bin_id AS BinId, j.since_iso AS SinceIso;
                """,
                new { Now = now },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return row is null
            ? null
            : new ClaimedSyncJobDto(
                row.JobId,
                new TenantId(row.TenantId),
                row.ChannelId,
                row.AccountId,
                row.JobType,
                row.CreateMissingSkus,
                row.ImportInitialStock,
                row.RetryUnmappedOrders,
                row.WarehouseId,
                row.BinId,
                row.SinceIso);
    }

    public async Task<SyncJobSnapshotDto?> UpdateJobProgressAsync(
        UpdateSyncJobProgressCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        if (!AllowedStatuses.Contains(command.Status))
        {
            throw new ArgumentException($"Unsupported sync job status '{command.Status}'.", nameof(command));
        }

        var now = timeProvider.GetUtcNow();
        DateTimeOffset? completedAt = command.Status is "Completed" or "Failed" ? now : null;
        var unmatchedJson = JsonSerializer.Serialize(command.UnmatchedListings ?? []);

        await using var conn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<SyncJobRow>(
            new CommandDefinition(
                """
                UPDATE integration_sync_jobs
                SET status = @Status,
                    pages_processed = @PagesProcessed,
                    fetched_count = @FetchedCount,
                    linked_count = @LinkedCount,
                    created_skus_count = @CreatedSkusCount,
                    stock_seeded_count = @StockSeededCount,
                    unmatched_count = @UnmatchedCount,
                    retried_orders_count = @RetriedOrdersCount,
                    allocated_orders_count = @AllocatedOrdersCount,
                    error_message = @ErrorMessage,
                    unmatched_listings_json = @UnmatchedListingsJson::jsonb,
                    completed_at = COALESCE(@CompletedAt, completed_at),
                    updated_at = @Now
                WHERE tenant_id = @TenantId AND job_id = @JobId
                RETURNING job_id AS JobId, channel_id AS ChannelId, account_id AS AccountId,
                          job_type AS JobType, status AS Status, pages_processed AS PagesProcessed,
                          fetched_count AS FetchedCount, linked_count AS LinkedCount,
                          created_skus_count AS CreatedSkusCount, stock_seeded_count AS StockSeededCount,
                          unmatched_count AS UnmatchedCount, retried_orders_count AS RetriedOrdersCount,
                          allocated_orders_count AS AllocatedOrdersCount, error_message AS ErrorMessage,
                          unmatched_listings_json::text AS UnmatchedListingsJson,
                          started_at AS StartedAt, completed_at AS CompletedAt;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    command.JobId,
                    command.Status,
                    command.PagesProcessed,
                    command.FetchedCount,
                    command.LinkedCount,
                    command.CreatedSkusCount,
                    command.StockSeededCount,
                    command.UnmatchedCount,
                    command.RetriedOrdersCount,
                    command.AllocatedOrdersCount,
                    command.ErrorMessage,
                    UnmatchedListingsJson = unmatchedJson,
                    CompletedAt = completedAt,
                    Now = now,
                },
                cancellationToken: ct)).ConfigureAwait(false);

        return row is null ? null : MapSnapshot(row);
    }

    private static SyncJobSnapshotDto MapSnapshot(SyncJobRow row)
    {
        var unmatched = string.IsNullOrWhiteSpace(row.UnmatchedListingsJson)
            ? []
            : JsonSerializer.Deserialize<List<UnmatchedSyncListingItem>>(row.UnmatchedListingsJson) ?? [];

        return new SyncJobSnapshotDto(
            row.JobId,
            row.ChannelId,
            row.AccountId,
            row.JobType,
            row.Status,
            row.PagesProcessed,
            row.FetchedCount,
            row.LinkedCount,
            row.CreatedSkusCount,
            row.StockSeededCount,
            row.UnmatchedCount,
            row.RetriedOrdersCount,
            row.AllocatedOrdersCount,
            row.ErrorMessage,
            unmatched,
            new DateTimeOffset(DateTime.SpecifyKind(row.StartedAt, DateTimeKind.Utc)),
            row.CompletedAt is { } c ? new DateTimeOffset(DateTime.SpecifyKind(c, DateTimeKind.Utc)) : null);
    }

    private sealed record SyncJobRow(
        Guid JobId,
        string ChannelId,
        string AccountId,
        string JobType,
        string Status,
        int PagesProcessed,
        int FetchedCount,
        int LinkedCount,
        int CreatedSkusCount,
        int StockSeededCount,
        int UnmatchedCount,
        int RetriedOrdersCount,
        int AllocatedOrdersCount,
        string? ErrorMessage,
        string UnmatchedListingsJson,
        DateTime StartedAt,
        DateTime? CompletedAt);

    private sealed record ClaimedJobRow(
        Guid JobId,
        Guid TenantId,
        string ChannelId,
        string AccountId,
        string JobType,
        bool CreateMissingSkus,
        bool ImportInitialStock,
        bool RetryUnmappedOrders,
        Guid WarehouseId,
        Guid BinId,
        string? SinceIso);
}
