using OmniHub.Platform.Abstractions;

namespace OmniHub.Orders.Contracts;

public sealed record OrderShippingAddressDto(
    string? RecipientName,
    string? Company,
    string? Address1,
    string? Address2,
    string? City,
    string? Province,
    string? PostalCode,
    string? Country,
    string? Phone);

public sealed record IngestOrderCommand(
    TenantId TenantId,
    string ChannelId,
    string ExternalOrderId,
    Guid WarehouseId,
    IReadOnlyList<IngestOrderLine> Lines,
    string? ExternalOrderNumber = null,
    DateTimeOffset? PlacedAt = null,
    string? CustomerName = null,
    string? CustomerEmail = null,
    string? CustomerPhone = null,
    OrderShippingAddressDto? ShippingAddress = null,
    decimal TotalAmount = 0m,
    string? Currency = null,
    string? FinancialStatus = null,
    string? PaymentMethod = null,
    bool IsCashOnDelivery = false,
    string? CustomerNote = null,
    string ChannelAccountId = "default",
    bool IsCancelled = false,
    string? CancelReason = null,
    bool IsFulfilled = false,
    string? CarrierCode = null,
    string? TrackingNumber = null);

public sealed record SyncExternalOrderLifecycleCommand(
    TenantId TenantId,
    string ChannelId,
    string ExternalOrderId,
    string? ExternalOrderNumber = null,
    DateTimeOffset? PlacedAt = null,
    string? CustomerName = null,
    string? CustomerEmail = null,
    string? CustomerPhone = null,
    OrderShippingAddressDto? ShippingAddress = null,
    decimal? TotalAmount = null,
    string? Currency = null,
    string? FinancialStatus = null,
    string? PaymentMethod = null,
    bool? IsCashOnDelivery = null,
    string? CustomerNote = null,
    bool IsCancelled = false,
    string? CancelReason = null,
    bool IsFulfilled = false,
    string? CarrierCode = null,
    string? TrackingNumber = null,
    string ChannelAccountId = "default");

public sealed record SyncExternalOrderLifecycleResult(
    Guid? OrderId,
    string? Status,
    bool Found,
    bool StockReleased = false,
    bool MarkedShipped = false);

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
    IReadOnlyList<OrderResolvedLineDto> ResolvedLines,
    string? ExternalOrderNumber = null,
    DateTimeOffset? PlacedAt = null,
    string? CustomerName = null,
    string? CustomerEmail = null,
    string? CustomerPhone = null,
    OrderShippingAddressDto? ShippingAddress = null,
    decimal TotalAmount = 0m,
    string Currency = "USD",
    string? FinancialStatus = null,
    string? PaymentMethod = null,
    bool IsCashOnDelivery = false,
    string? CustomerNote = null,
    string ChannelAccountId = "default");

public sealed record OrderSummaryDto(
    Guid OrderId,
    string ChannelId,
    string ExternalOrderId,
    Guid WarehouseId,
    string Status,
    string? StatusReason,
    string? TrackingNumber,
    DateTimeOffset CreatedAt,
    string? ExternalOrderNumber = null,
    DateTimeOffset? PlacedAt = null,
    string? CustomerName = null,
    decimal TotalAmount = 0m,
    string Currency = "USD",
    string? FinancialStatus = null,
    bool IsCashOnDelivery = false,
    string ChannelAccountId = "default");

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
    Task<SyncExternalOrderLifecycleResult> SyncExternalLifecycleAsync(SyncExternalOrderLifecycleCommand command, CancellationToken ct = default);
    Task<RetryAllocationResult?> RetryAllocationAsync(TenantId tenantId, Guid orderId, CancellationToken ct = default);
    Task<CommitOrderPickResult> CommitPickLineAsync(CommitOrderPickCommand command, CancellationToken ct = default);
    Task CancelAsync(TenantId tenantId, Guid orderId, string idempotencyKey, CancellationToken ct = default);
    Task AttachShipmentAsync(TenantId tenantId, Guid orderId, string carrierCode, string trackingNumber, CancellationToken ct = default);
    Task<OrderDetailDto?> GetOrderAsync(TenantId tenantId, Guid orderId, CancellationToken ct = default);
    Task<IReadOnlyList<OrderSummaryDto>> ListOrdersAsync(TenantId tenantId, string? statusFilter = null, CancellationToken ct = default);
    Task<BatchPickListDto> GenerateBatchPickListAsync(TenantId tenantId, IReadOnlyList<Guid> orderIds, CancellationToken ct = default);
    Task<int> BulkUpdateStatusAsync(TenantId tenantId, IReadOnlyList<Guid> orderIds, string targetStatus, CancellationToken ct = default);
}
