using OmniHub.Platform.Abstractions;

namespace OmniHub.Inventory.Contracts;

public sealed record ReserveInventoryCommand(
    TenantId TenantId,
    Guid OrderId,
    Guid WarehouseId,
    string IdempotencyKey,
    IReadOnlyList<ReserveLineItem> Lines);

public sealed record ReserveLineItem(Guid SkuId, long Quantity);

public sealed record ReservationResult(bool Succeeded, string? FailureReason = null);

public sealed record ReleaseReservationCommand(
    TenantId TenantId,
    Guid OrderId,
    string IdempotencyKey);

public sealed record ReleaseResult(bool AlreadyReleased);

public sealed record CommitPickCommand(
    TenantId TenantId,
    Guid OrderId,
    Guid WarehouseId,
    Guid BinId,
    Guid SkuId,
    long Quantity,
    string IdempotencyKey,
    bool UseFefo = false);

public sealed record PickCommitResult(bool AlreadyCommitted);

public sealed record ReceiveInventoryCommand(
    TenantId TenantId,
    Guid WarehouseId,
    Guid BinId,
    Guid SkuId,
    long Quantity,
    decimal UnitCost,
    string Currency,
    string IdempotencyKey,
    string? BatchNumber = null,
    DateOnly? ExpiryDate = null,
    Guid? PurchaseOrderId = null);

public sealed record AdjustInventoryCommand(
    TenantId TenantId,
    Guid WarehouseId,
    Guid SkuId,
    long DeltaQuantity,
    string Reason,
    string IdempotencyKey,
    Guid? BinId = null,
    decimal UnitCost = 0m,
    string Currency = "USD");

public enum ReturnCondition
{
    Sellable,
    Damaged,
}

public sealed record RestockReturnCommand(
    TenantId TenantId,
    Guid OrderId,
    Guid WarehouseId,
    Guid BinId,
    Guid SkuId,
    long Quantity,
    decimal UnitCost,
    string Currency,
    ReturnCondition Condition,
    string IdempotencyKey);

public sealed record RestockReturnResult(bool AlreadyProcessed, bool RestockedToSellable);

public sealed record ReconcileExternalStockCommand(
    TenantId TenantId,
    Guid WarehouseId,
    Guid SkuId,
    long ExternalAvailableQty,
    string SourceChannelId,
    string SourceAccountId,
    string IdempotencyKey);

public sealed record ReconcileExternalStockResult(
    bool Changed,
    long OnHandDelta,
    long NewOnHandQty,
    long NewAvailableQty);

public sealed record InventoryBalanceSnapshot(
    TenantId TenantId,
    Guid WarehouseId,
    Guid SkuId,
    long OnHandQty,
    long ReservedQty,
    long AvailableQty,
    long Version);

public sealed record InventorySummaryDto(
    long TotalSkus,
    long TotalOnHand,
    long TotalReserved,
    long TotalAvailable,
    long LowStockSkus,
    long OutOfStockSkus);

public sealed record InventoryLedgerEntryDto(
    Guid LedgerId,
    Guid WarehouseId,
    Guid? BinId,
    Guid SkuId,
    string MovementType,
    long OnHandDelta,
    long ReservedDelta,
    decimal? UnitCost,
    string? Currency,
    string ReferenceType,
    Guid? ReferenceId,
    DateTimeOffset CreatedAt,
    string ActorType = ActorTypes.System,
    Guid? ActorId = null,
    Guid? OnBehalfOfUserId = null,
    string? CorrelationId = null,
    string? ReasonRef = null);

/// <summary>
/// Deep module facade for all inventory mutations (ADR-002).
/// Implementations own lock ordering, idempotency, FIFO/FEFO cost layers, and outbox atomicity.
/// </summary>
public interface IInventoryLedger
{
    Task<ReservationResult> ReserveAsync(ReserveInventoryCommand command, CancellationToken ct = default);
    Task<ReleaseResult> ReleaseAsync(ReleaseReservationCommand command, CancellationToken ct = default);
    Task<PickCommitResult> CommitPickAsync(CommitPickCommand command, CancellationToken ct = default);
    Task ReceiveAsync(ReceiveInventoryCommand command, CancellationToken ct = default);
    Task AdjustAsync(AdjustInventoryCommand command, CancellationToken ct = default);
    Task<ReconcileExternalStockResult> ReconcileExternalStockAsync(ReconcileExternalStockCommand command, CancellationToken ct = default);
    Task<RestockReturnResult> RestockReturnAsync(RestockReturnCommand command, CancellationToken ct = default);
    Task<InventoryBalanceSnapshot?> GetBalanceAsync(TenantId tenantId, Guid warehouseId, Guid skuId, CancellationToken ct = default);
    Task<InventorySummaryDto> GetSummaryAsync(TenantId tenantId, CancellationToken ct = default);
    Task<IReadOnlyList<InventoryBalanceSnapshot>> ListBalancesAsync(TenantId tenantId, string? filter = null, int limit = 100, int offset = 0, CancellationToken ct = default);
    Task<IReadOnlyList<InventoryLedgerEntryDto>> ListLedgerEntriesAsync(
        TenantId tenantId,
        Guid? skuId = null,
        int limit = 100,
        Guid? referenceId = null,
        CancellationToken ct = default);
}
