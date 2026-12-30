using OmniHub.Platform.Abstractions;

namespace OmniHub.Shipping.Contracts;

public sealed record ShipmentParcelInput(
    decimal WeightKg,
    decimal? LengthCm = null,
    decimal? WidthCm = null,
    decimal? HeightCm = null,
    [property: UntrustedExternalText("shipment_contents")] string? Contents = null);

public sealed record ShipmentSenderOverrideInput(
    string? Name = null,
    string? ContactPerson = null,
    string? Phone = null,
    string? Email = null,
    string? County = null,
    string? City = null,
    string? Street = null,
    string? PostalCode = null,
    string? Iban = null);

public sealed record CreateShipmentCommand(
    TenantId TenantId,
    Guid OrderId,
    string CarrierCode,
    string ChannelAccountId,
    string IdempotencyKey,
    string ServiceCode = "STANDARD",
    string LabelFormat = "PDF",
    string LabelPaperSize = "A6",
    decimal? CashOnDeliveryAmount = null,
    string? Currency = null,
    string? PickupPointId = null,
    [property: UntrustedExternalText("shipment_notes")] string? Notes = null,
    IReadOnlyList<ShipmentParcelInput>? Parcels = null,
    ShipmentSenderOverrideInput? SenderOverride = null);

public sealed record ShipmentParcelDto(
    Guid ParcelId,
    int SequenceNumber,
    decimal WeightKg,
    decimal? LengthCm,
    decimal? WidthCm,
    decimal? HeightCm,
    [property: UntrustedExternalText("shipment_contents")] string? Contents);

public sealed record ShipmentDto(
    Guid ShipmentId,
    Guid OrderId,
    string CarrierCode,
    string ChannelAccountId,
    string ServiceCode,
    string Status,
    string IdempotencyKey,
    string? TrackingNumber,
    string? CarrierRef,
    string LabelFormat,
    string LabelPaperSize,
    bool HasLabel,
    decimal WeightKg,
    decimal CashOnDeliveryAmount,
    string Currency,
    string? PickupPointId,
    string? ChannelId,
    string? ExternalOrderId,
    string? OrderChannelAccountId,
    bool ChannelNotified,
    string? SafeErrorMessage,
    int AttemptCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<ShipmentParcelDto> Parcels,
    IReadOnlyList<OperationalAffordance>? AllowedActions = null);

public sealed record ClaimedShipmentDto(
    Guid ShipmentId,
    TenantId TenantId,
    Guid OrderId,
    string CarrierCode,
    string ChannelAccountId,
    string ServiceCode,
    string Status,
    string IdempotencyKey,
    string? TrackingNumber,
    string LabelFormat,
    string LabelPaperSize,
    decimal WeightKg,
    int ParcelCount,
    decimal? LengthCm,
    decimal? WidthCm,
    decimal? HeightCm,
    [property: UntrustedExternalText("shipment_contents")] string? Contents,
    decimal CashOnDeliveryAmount,
    string Currency,
    string? PickupPointId,
    [property: UntrustedExternalText("buyer_shipping_address")] string RecipientName,
    [property: UntrustedExternalText("buyer_shipping_address")] string RecipientStreet,
    [property: UntrustedExternalText("buyer_shipping_address")] string RecipientCity,
    [property: UntrustedExternalText("buyer_shipping_address")] string? RecipientCounty,
    [property: UntrustedExternalText("buyer_shipping_address")] string RecipientPostalCode,
    string RecipientCountry,
    [property: UntrustedExternalText("buyer_shipping_address")] string? RecipientPhone,
    [property: UntrustedExternalText("buyer_shipping_address")] string? RecipientEmail,
    string? ChannelId,
    string? ExternalOrderId,
    string? OrderChannelAccountId,
    [property: UntrustedExternalText("shipment_notes")] string? Notes,
    string? SenderOverrideJson);

public sealed record CompleteShipmentCommand(
    TenantId TenantId,
    Guid ShipmentId,
    string TrackingNumber,
    string CarrierRef,
    string LabelFormat,
    byte[]? LabelBytes,
    bool ChannelNotified,
    bool IsShadowSimulated = false);

public sealed record ShipmentLabelFile(
    string FileName,
    string ContentType,
    byte[] Payload);

public interface IShippingService
{
    Task<ShipmentDto> CreateShipmentAsync(CreateShipmentCommand command, CancellationToken ct = default);
    Task<ShipmentDto?> GetShipmentAsync(TenantId tenantId, Guid shipmentId, CancellationToken ct = default);
    Task<IReadOnlyList<ShipmentDto>> ListShipmentsAsync(TenantId tenantId, Guid? orderId = null, CancellationToken ct = default);
    Task<ShipmentDto?> RequestCancellationAsync(TenantId tenantId, Guid shipmentId, CancellationToken ct = default);
    Task<ShipmentLabelFile?> GetLabelFileAsync(TenantId tenantId, Guid shipmentId, CancellationToken ct = default);
}

public interface IShipmentWorkerStore
{
    Task<ClaimedShipmentDto?> ClaimNextPendingShipmentAsync(string cellId, CancellationToken ct = default);
    Task<ClaimedShipmentDto?> ClaimNextReconciliationShipmentAsync(string cellId, CancellationToken ct = default);
    Task<ClaimedShipmentDto?> ClaimNextCancellationShipmentAsync(string cellId, CancellationToken ct = default);
    Task<ShipmentDto?> CompleteShipmentAsync(CompleteShipmentCommand command, CancellationToken ct = default);
    Task<ShipmentDto?> MarkReconcilingAsync(TenantId tenantId, Guid shipmentId, string diagnosticReason, CancellationToken ct = default);
    Task<ShipmentDto?> MarkRetryScheduledAsync(TenantId tenantId, Guid shipmentId, TimeSpan retryAfter, string reason, CancellationToken ct = default);
    Task<ShipmentDto?> MarkFailedPermanentAsync(TenantId tenantId, Guid shipmentId, string safeErrorMessage, CancellationToken ct = default);
    Task<ShipmentDto?> CompleteCancellationAsync(TenantId tenantId, Guid shipmentId, bool cancelled, string? safeErrorMessage, CancellationToken ct = default);
}
