using OmniHub.Platform.Abstractions;

namespace OmniHub.Integrations.Contracts;

public sealed record UnmatchedSyncListingItem(
    string ExternalListingId,
    string ExternalSku,
    string Title,
    decimal Price,
    string Currency);

public sealed record SyncJobSnapshotDto(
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
    IReadOnlyList<UnmatchedSyncListingItem> UnmatchedListings,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt);

public sealed record EnqueueListingSyncCommand(
    TenantId TenantId,
    string ChannelId,
    string AccountId,
    bool CreateMissingSkus,
    bool ImportInitialStock,
    bool RetryUnmappedOrders,
    Guid WarehouseId,
    Guid BinId);

public sealed record EnqueueOrderSyncCommand(
    TenantId TenantId,
    string ChannelId,
    string AccountId,
    string? SinceIso,
    Guid WarehouseId);

public sealed record ClaimedSyncJobDto(
    Guid JobId,
    TenantId TenantId,
    string ChannelId,
    string AccountId,
    string JobType,
    bool CreateMissingSkus,
    bool ImportInitialStock,
    bool RetryUnmappedOrders,
    Guid WarehouseId,
    Guid BinId,
    string? SinceIso);

public sealed record UpdateSyncJobProgressCommand(
    TenantId TenantId,
    Guid JobId,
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
    IReadOnlyList<UnmatchedSyncListingItem> UnmatchedListings);

public interface ISyncJobStore
{
    Task<SyncJobSnapshotDto> EnqueueListingSyncAsync(EnqueueListingSyncCommand command, CancellationToken ct = default);
    Task<SyncJobSnapshotDto> EnqueueOrderSyncAsync(EnqueueOrderSyncCommand command, CancellationToken ct = default);
    Task<SyncJobSnapshotDto?> GetJobAsync(TenantId tenantId, Guid jobId, CancellationToken ct = default);
    Task<ClaimedSyncJobDto?> ClaimNextPendingJobAsync(string cellId, CancellationToken ct = default);
    Task<SyncJobSnapshotDto?> UpdateJobProgressAsync(UpdateSyncJobProgressCommand command, CancellationToken ct = default);
}
