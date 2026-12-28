using OmniHub.Platform.Abstractions;

namespace OmniHub.Orders.Contracts;

public sealed record IngestOrderCommand(
    TenantId TenantId,
    string ChannelId,
    string ExternalOrderId,
    Guid WarehouseId,
    IReadOnlyList<IngestOrderLine> Lines);

public sealed record IngestOrderLine(string ExternalSku, long Quantity, decimal UnitPrice, string Currency);

public sealed record IngestOrderResult(Guid OrderId, string Status, bool AlreadyIngested, string? StatusReason = null);

public sealed record CommitOrderPickCommand(
    TenantId TenantId,
    Guid OrderId,
    Guid BinId,
    Guid SkuId,
    long Quantity,
    string IdempotencyKey,
    bool UseFefo = false);

public sealed record CommitOrderPickResult(bool AlreadyCommitted, string OrderStatus);

public sealed record OrderResolvedLineDto(
    Guid SkuId,
    long Quantity,
    long PickedQty,
    string? SkuCode = null,
    string? ProductName = null);

public sealed record OrderDetailDto(
    Guid OrderId,
    string ChannelId,
    string ExternalOrderId,
    Guid WarehouseId,
    string Status,
    string? StatusReason,
    string? CarrierCode,
    string? TrackingNumber,
    DateTimeOffset CreatedAt,
    IReadOnlyList<OrderResolvedLineDto> ResolvedLines);

public sealed record OrderSummaryDto(
    Guid OrderId,
    string ChannelId,
    string ExternalOrderId,
    Guid WarehouseId,
    string Status,
    string? StatusReason,
    string? TrackingNumber,
    DateTimeOffset CreatedAt);

public sealed record BatchPickItemDto(Guid SkuId, long TotalRemainingQty, int OrderCount);

public sealed record BatchPickListDto(IReadOnlyList<Guid> OrderIds, IReadOnlyList<BatchPickItemDto> Items);

public sealed record RetryAllocationResult(
    Guid OrderId,
    string Status,
    bool AlreadyAllocated,
    string? StatusReason = null);

public interface IOrderIntake
{
    Task<IngestOrderResult> IngestAsync(IngestOrderCommand command, CancellationToken ct = default);
    Task<RetryAllocationResult?> RetryAllocationAsync(TenantId tenantId, Guid orderId, CancellationToken ct = default);
    Task<CommitOrderPickResult> CommitPickLineAsync(CommitOrderPickCommand command, CancellationToken ct = default);
    Task CancelAsync(TenantId tenantId, Guid orderId, string idempotencyKey, CancellationToken ct = default);
    Task AttachShipmentAsync(TenantId tenantId, Guid orderId, string carrierCode, string trackingNumber, CancellationToken ct = default);
    Task<OrderDetailDto?> GetOrderAsync(TenantId tenantId, Guid orderId, CancellationToken ct = default);
    Task<IReadOnlyList<OrderSummaryDto>> ListOrdersAsync(TenantId tenantId, string? statusFilter = null, CancellationToken ct = default);
    Task<BatchPickListDto> GenerateBatchPickListAsync(TenantId tenantId, IReadOnlyList<Guid> orderIds, CancellationToken ct = default);
    Task<int> BulkUpdateStatusAsync(TenantId tenantId, IReadOnlyList<Guid> orderIds, string targetStatus, CancellationToken ct = default);
}
