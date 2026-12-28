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

public sealed record CanonicalOrderEvent(
    TenantId TenantId,
    string ChannelId,
    string ExternalOrderId,
    string IdempotencyKey,
    IReadOnlyList<CanonicalOrderLine> Lines,
    string? RawDiagnosticPayload = null);

public sealed record OrderPollPage(IReadOnlyList<CanonicalOrderEvent> Orders, SyncCursor NextCursor);

public sealed record CanonicalChannelListing(
    string ExternalListingId,
    string ExternalSku,
    string Title,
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

public sealed record CanonicalShipmentRequest(
    TenantId TenantId,
    string ChannelAccountId,
    Guid OrderId,
    string RecipientName,
    string Street,
    string PostalCode,
    string City,
    string CountryCode,
    decimal WeightKg,
    string? ChannelId = null,
    string? ExternalOrderId = null);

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

public interface IOrderProvider
{
    string ChannelId { get; }

    Task<CanonicalOrderEvent> ParseWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        CancellationToken ct = default);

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
}
