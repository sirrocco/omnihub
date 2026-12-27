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
    string IdempotencyKey);

public sealed record PickCommitResult(bool AlreadyCommitted);

public sealed record ReceiveInventoryCommand(
    TenantId TenantId,
    Guid WarehouseId,
    Guid BinId,
    Guid SkuId,
    long Quantity,
    decimal UnitCost,
    string Currency,
    string IdempotencyKey);

public sealed record AdjustInventoryCommand(
    TenantId TenantId,
    Guid WarehouseId,
    Guid SkuId,
    long DeltaQuantity,
    string Reason,
    string IdempotencyKey);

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
}
