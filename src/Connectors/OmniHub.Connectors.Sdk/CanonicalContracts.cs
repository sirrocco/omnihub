using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Sdk;

public enum LabelFormat
{
    Pdf,
    Zpl,
}

public enum CarrierErrorCode
{
    ValidationFailed,
    InvalidAddress,
    OverweightParcel,
    Unauthorized,
    UnknownPermanent,
}

public enum ConnectorErrorCode
{
    InvalidSignature,
    Unauthorized,
    ValidationFailed,
    RateLimited,
    TransientUpstream,
    UnknownPermanent,
}

public sealed record SyncCursor(string Value);

/// <summary>
/// Exception carrying a pre-sanitized, operator-safe message (never containing secrets, SQL, or stack traces)
/// that HTTP boundaries may safely surface to authenticated tenant operators.
/// </summary>
public sealed class ConnectorOperationException(string safeMessage, int? upstreamStatusCode = null, Exception? inner = null)
    : Exception(safeMessage, inner)
{
    public int? UpstreamStatusCode { get; } = upstreamStatusCode;
}

public sealed record CanonicalOrderLine(string ExternalSku, long Quantity, decimal UnitPrice, string Currency);

public sealed record CanonicalShippingAddress(
    [property: UntrustedExternalText("buyer_shipping_address")] string? RecipientName,
    [property: UntrustedExternalText("buyer_shipping_address")] string? Company,
    [property: UntrustedExternalText("buyer_shipping_address")] string? Address1,
    [property: UntrustedExternalText("buyer_shipping_address")] string? Address2,
    [property: UntrustedExternalText("buyer_shipping_address")] string? City,
    [property: UntrustedExternalText("buyer_shipping_address")] string? Province,
    [property: UntrustedExternalText("buyer_shipping_address")] string? PostalCode,
    string? Country,
    [property: UntrustedExternalText("buyer_shipping_address")] string? Phone);

public sealed record CanonicalOrderEvent(
    TenantId TenantId,
    string ChannelId,
    string ExternalOrderId,
    string IdempotencyKey,
    IReadOnlyList<CanonicalOrderLine> Lines,
    [property: UntrustedExternalText("vendor_raw_payload")] string? RawDiagnosticPayload = null,
    string? ExternalOrderNumber = null,
    DateTimeOffset? PlacedAt = null,
    [property: UntrustedExternalText("buyer_identity")] string? CustomerName = null,
    [property: UntrustedExternalText("buyer_identity")] string? CustomerEmail = null,
    [property: UntrustedExternalText("buyer_identity")] string? CustomerPhone = null,
    CanonicalShippingAddress? ShippingAddress = null,
    decimal TotalAmount = 0m,
    string Currency = "USD",
    string? FinancialStatus = null,
    string? PaymentMethod = null,
    bool IsCashOnDelivery = false,
    [property: UntrustedExternalText("buyer_note")] string? CustomerNote = null,
    bool IsCancelled = false,
    [property: UntrustedExternalText("channel_cancel_reason")] string? CancelReason = null,
    bool IsFulfilled = false,
    string? CarrierCode = null,
    string? TrackingNumber = null);

public sealed record OrderPollPage(IReadOnlyList<CanonicalOrderEvent> Orders, SyncCursor NextCursor);

public sealed record CanonicalChannelListing(
    string ExternalListingId,
    string ExternalSku,
    [property: UntrustedExternalText("vendor_listing_title")] string Title,
    decimal Price,
    string Currency,
    long? ChannelStock = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record ChannelListingPage(
    IReadOnlyList<CanonicalChannelListing> Listings,
    SyncCursor? NextCursor);

public abstract record ListingSyncOutcome
{
    public sealed record Updated : ListingSyncOutcome;
    public sealed record AlreadyEnded : ListingSyncOutcome;
    public sealed record ShadowIntercepted(string Operation, string Summary) : ListingSyncOutcome;
    public sealed record RetryableFailure(TimeSpan? RetryAfter, string Reason) : ListingSyncOutcome;
    public sealed record RejectedPermanent(ConnectorErrorCode Code, string SafeMessage) : ListingSyncOutcome;
}

public sealed record CanonicalSenderOverride(
    string? Name = null,
    string? ContactPerson = null,
    string? Phone = null,
    string? Email = null,
    string? County = null,
    string? City = null,
    string? Street = null,
    string? PostalCode = null,
    string? Iban = null);

public sealed record CanonicalShipmentRequest(
    TenantId TenantId,
    string ChannelAccountId,
    Guid OrderId,
    [property: UntrustedExternalText("buyer_shipping_address")] string RecipientName,
    [property: UntrustedExternalText("buyer_shipping_address")] string Street,
    [property: UntrustedExternalText("buyer_shipping_address")] string PostalCode,
    [property: UntrustedExternalText("buyer_shipping_address")] string City,
    string CountryCode,
    decimal WeightKg,
    string? ChannelId = null,
    string? ExternalOrderId = null,
    [property: UntrustedExternalText("buyer_shipping_address")] string? County = null,
    [property: UntrustedExternalText("buyer_shipping_address")] string? RecipientPhone = null,
    [property: UntrustedExternalText("buyer_shipping_address")] string? RecipientEmail = null,
    string ServiceCode = "STANDARD",
    LabelFormat RequestedLabelFormat = LabelFormat.Pdf,
    string LabelPaperSize = "A6",
    decimal CashOnDeliveryAmount = 0m,
    string Currency = "RON",
    string? PickupPointId = null,
    int ParcelCount = 1,
    decimal? LengthCm = null,
    decimal? WidthCm = null,
    decimal? HeightCm = null,
    [property: UntrustedExternalText("shipment_contents")] string? Contents = null,
    [property: UntrustedExternalText("shipment_notes")] string? Notes = null,
    CanonicalSenderOverride? SenderOverride = null);

public abstract record LabelCreationOutcome
{
    public sealed record Created(
        string TrackingNumber,
        byte[] LabelPayload,
        LabelFormat Format,
        string CarrierRef,
        bool ChannelAlreadyNotified = false) : LabelCreationOutcome;

    public sealed record ShadowSimulated(
        string TrackingNumber,
        LabelFormat Format,
        string Summary) : LabelCreationOutcome;

    public sealed record RejectedPermanent(CarrierErrorCode Code, string SafeMessage) : LabelCreationOutcome;
    public sealed record RetryableFailure(TimeSpan? RetryAfter, string Reason) : LabelCreationOutcome;
    public sealed record UncertainTimeout(string IdempotencyKey, string DiagnosticReason) : LabelCreationOutcome;
}

public abstract record LabelReconciliationOutcome
{
    public sealed record Found(LabelCreationOutcome.Created Label) : LabelReconciliationOutcome;
    public sealed record ConfirmedNotCreated : LabelReconciliationOutcome;
    public sealed record RetryableFailure(TimeSpan? RetryAfter, string Reason) : LabelReconciliationOutcome;
}

public abstract record LabelCancellationOutcome
{
    public sealed record Cancelled(string TrackingNumber) : LabelCancellationOutcome;
    public sealed record ShadowSimulated(string TrackingNumber, string Summary) : LabelCancellationOutcome;
    public sealed record AlreadyPickedUp(string SafeMessage) : LabelCancellationOutcome;
    public sealed record NotFound : LabelCancellationOutcome;
    public sealed record RejectedPermanent(CarrierErrorCode Code, string SafeMessage) : LabelCancellationOutcome;
    public sealed record RetryableFailure(TimeSpan? RetryAfter, string Reason) : LabelCancellationOutcome;
}

public sealed record CanonicalInventoryLevelEvent(
    TenantId TenantId,
    string ChannelId,
    string ChannelAccountId,
    string ExternalListingId,
    long AvailableQty,
    string? ExternalEventId = null);

public interface IInventoryWebhookProvider
{
    string ChannelId { get; }
    string WebhookSignatureHeaderName => "X-Webhook-Signature";
    string? WebhookTopicHeaderName => null;
    bool CanHandleInventoryWebhook(string? webhookTopic);

    Task<CanonicalInventoryLevelEvent?> ParseInventoryWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        string? webhookTopic,
        CancellationToken ct = default);
}

public interface IOrderProvider
{
    string ChannelId { get; }

    string WebhookSignatureHeaderName => "X-Webhook-Signature";

    string? WebhookTopicHeaderName => null;

    Task<CanonicalOrderEvent> ParseWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        CancellationToken ct = default);

    Task<CanonicalOrderEvent> ParseWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        string? webhookTopic,
        CancellationToken ct = default) =>
        ParseWebhookAsync(tenantId, channelAccountId, rawBody, signatureHeader, ct);

    Task<OrderPollPage> PollOrdersSinceAsync(
        TenantId tenantId,
        string channelAccountId,
        SyncCursor cursor,
        CancellationToken ct = default);
}

public interface IListingCatalogProvider
{
    string ChannelId { get; }

    Task<ChannelListingPage> FetchListingsPageAsync(
        TenantId tenantId,
        string channelAccountId,
        SyncCursor? cursor = null,
        CancellationToken ct = default);
}

public interface IListingPublisher
{
    string ChannelId { get; }

    Task<ListingSyncOutcome> PushStockAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        long availableQty,
        CancellationToken ct = default);

    Task<ListingSyncOutcome> PushPriceAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        decimal price,
        string currency,
        CancellationToken ct = default);

    Task<ListingSyncOutcome> PushTrackingAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalOrderId,
        string carrierCode,
        string trackingNumber,
        CancellationToken ct = default);
}

public interface ICarrierGateway
{
    string CarrierCode { get; }

    Task<LabelCreationOutcome> CreateLabelAsync(
        CanonicalShipmentRequest request,
        string idempotencyKey,
        CancellationToken ct = default);

    Task<LabelReconciliationOutcome> ReconcileLabelAsync(
        TenantId tenantId,
        string channelAccountId,
        string idempotencyKey,
        CancellationToken ct = default);

    Task<LabelCancellationOutcome> CancelLabelAsync(
        TenantId tenantId,
        string channelAccountId,
        string trackingNumber,
        CancellationToken ct = default) =>
        Task.FromResult<LabelCancellationOutcome>(
            new LabelCancellationOutcome.RejectedPermanent(
                CarrierErrorCode.ValidationFailed,
                $"Carrier '{CarrierCode}' does not support automated label cancellation."));
}
