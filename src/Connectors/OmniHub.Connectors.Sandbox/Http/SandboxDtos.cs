using System.Text.Json.Serialization;

namespace OmniHub.Connectors.Sandbox;

internal sealed class SandboxOptions
{
    public const string SectionName = "Connectors:Sandbox";

    public string BaseUrl { get; set; } = "https://sandbox.omnihub.local";
    public bool AllowLocalEndpoints { get; set; } = true;
    public string WebhookSecret { get; set; } = "sandbox-webhook-secret";
    public int RateLimitPermitLimit { get; set; } = 20;
    public int RateLimitTokensPerPeriod { get; set; } = 20;
    public int RateLimitReplenishmentSeconds { get; set; } = 1;
}

internal sealed record SandboxOrderPayload(
    string OrderId,
    IReadOnlyList<SandboxOrderLinePayload> Items);

internal sealed record SandboxOrderLinePayload(
    string OfferSku,
    long Qty,
    decimal UnitPrice,
    string Currency);

internal sealed record SandboxPollResponse(
    IReadOnlyList<SandboxOrderPayload> Orders,
    string NextCursor);

internal sealed record SandboxStockUpdateRequest(long Quantity);

internal sealed record SandboxPriceUpdateRequest(decimal Price, string Currency);

internal sealed record SandboxTrackingUpdateRequest(string CarrierCode, string TrackingNumber);

internal sealed record SandboxCreateLabelRequest(
    string IdempotencyKey,
    Guid OrderId,
    string RecipientName,
    string Street,
    string PostalCode,
    string City,
    string CountryCode,
    decimal WeightKg);

internal sealed record SandboxLabelResponse(
    string TrackingNumber,
    string LabelBase64,
    string Format,
    string CarrierReference);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SandboxOrderPayload))]
[JsonSerializable(typeof(SandboxPollResponse))]
[JsonSerializable(typeof(SandboxStockUpdateRequest))]
[JsonSerializable(typeof(SandboxPriceUpdateRequest))]
[JsonSerializable(typeof(SandboxTrackingUpdateRequest))]
[JsonSerializable(typeof(SandboxCreateLabelRequest))]
[JsonSerializable(typeof(SandboxLabelResponse))]
internal sealed partial class SandboxJsonContext : JsonSerializerContext;
