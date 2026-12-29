using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmniHub.Connectors.Shopify;

/// <summary>
/// Connector-wide platform defaults only. Per-tenant shop URLs, access tokens,
/// webhook secrets, and location IDs are resolved dynamically via IChannelAccountConfigResolver.
/// </summary>
internal sealed class ShopifyOptions
{
    public const string SectionName = "Connectors:Shopify";

    public string ApiVersion { get; set; } = "2026-01";
    public bool AllowLocalEndpoints { get; set; }

    // Shopify REST Admin API default leaky bucket: 40 burst, 2 req/sec per store.
    public int RateLimitPermitLimit { get; set; } = 40;
    public int RateLimitTokensPerPeriod { get; set; } = 2;
    public int RateLimitReplenishmentSeconds { get; set; } = 1;
}

internal sealed record ShopifyOrderLineDto(
    [property: JsonPropertyName("sku")] string? Sku,
    [property: JsonPropertyName("variant_id"), JsonConverter(typeof(FlexibleStringIdConverter))] string? VariantId,
    [property: JsonPropertyName("quantity")] long Quantity,
    [property: JsonPropertyName("price")] string Price);

internal sealed record ShopifyCustomerDto(
    [property: JsonPropertyName("first_name")] string? FirstName,
    [property: JsonPropertyName("last_name")] string? LastName,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("phone")] string? Phone);

internal sealed record ShopifyShippingAddressDto(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("company")] string? Company,
    [property: JsonPropertyName("address1")] string? Address1,
    [property: JsonPropertyName("address2")] string? Address2,
    [property: JsonPropertyName("city")] string? City,
    [property: JsonPropertyName("province")] string? Province,
    [property: JsonPropertyName("zip")] string? Zip,
    [property: JsonPropertyName("country")] string? Country,
    [property: JsonPropertyName("phone")] string? Phone);

internal sealed record ShopifyFulfillmentSummaryDto(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("tracking_company")] string? TrackingCompany,
    [property: JsonPropertyName("tracking_number")] string? TrackingNumber);

internal sealed record ShopifyOrderDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringIdConverter))] string Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("total_price")] string? TotalPrice,
    [property: JsonPropertyName("financial_status")] string? FinancialStatus,
    [property: JsonPropertyName("fulfillment_status")] string? FulfillmentStatus,
    [property: JsonPropertyName("payment_gateway_names")] IReadOnlyList<string>? PaymentGatewayNames,
    [property: JsonPropertyName("created_at")] string? CreatedAt,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt,
    [property: JsonPropertyName("cancelled_at")] string? CancelledAt,
    [property: JsonPropertyName("cancel_reason")] string? CancelReason,
    [property: JsonPropertyName("note")] string? Note,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("phone")] string? Phone,
    [property: JsonPropertyName("customer")] ShopifyCustomerDto? Customer,
    [property: JsonPropertyName("shipping_address")] ShopifyShippingAddressDto? ShippingAddress,
    [property: JsonPropertyName("fulfillments")] IReadOnlyList<ShopifyFulfillmentSummaryDto>? Fulfillments,
    [property: JsonPropertyName("line_items")] IReadOnlyList<ShopifyOrderLineDto> LineItems);

internal sealed record ShopifyOrdersListResponse(
    [property: JsonPropertyName("orders")] IReadOnlyList<ShopifyOrderDto> Orders);

internal sealed record ShopifyProductVariantDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringIdConverter))] string Id,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("sku")] string? Sku,
    [property: JsonPropertyName("price")] string Price,
    [property: JsonPropertyName("inventory_item_id"), JsonConverter(typeof(FlexibleStringIdConverter))] string InventoryItemId,
    [property: JsonPropertyName("inventory_quantity")] long? InventoryQuantity);

internal sealed record ShopifyProductDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringIdConverter))] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("variants")] IReadOnlyList<ShopifyProductVariantDto> Variants);

internal sealed record ShopifyProductsListResponse(
    [property: JsonPropertyName("products")] IReadOnlyList<ShopifyProductDto> Products);

internal sealed record ShopifyGraphQlRequest(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("variables")] Dictionary<string, object?> Variables);

internal sealed record ShopifyGraphQlError(
    [property: JsonPropertyName("message")] string Message);

internal sealed record ShopifyInventoryQuantityDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("quantity")] long Quantity);

internal sealed record ShopifyInventoryLevelNodeDto(
    [property: JsonPropertyName("quantities")] IReadOnlyList<ShopifyInventoryQuantityDto>? Quantities);

internal sealed record ShopifyInventoryLevelConnectionDto(
    [property: JsonPropertyName("nodes")] IReadOnlyList<ShopifyInventoryLevelNodeDto>? Nodes);

internal sealed record ShopifyGraphQlInventoryItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("inventoryLevels")] ShopifyInventoryLevelConnectionDto? InventoryLevels);

internal sealed record ShopifyGraphQlVariantNodeDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sku")] string? Sku,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("price")] string Price,
    [property: JsonPropertyName("inventoryQuantity")] long? InventoryQuantity,
    [property: JsonPropertyName("inventoryItem")] ShopifyGraphQlInventoryItemDto? InventoryItem);

internal sealed record ShopifyGraphQlPageInfoDto(
    [property: JsonPropertyName("hasNextPage")] bool HasNextPage,
    [property: JsonPropertyName("endCursor")] string? EndCursor);

internal sealed record ShopifyGraphQlVariantConnectionDto(
    [property: JsonPropertyName("nodes")] IReadOnlyList<ShopifyGraphQlVariantNodeDto> Nodes,
    [property: JsonPropertyName("pageInfo")] ShopifyGraphQlPageInfoDto PageInfo);

internal sealed record ShopifyGraphQlVariantsDataDto(
    [property: JsonPropertyName("productVariants")] ShopifyGraphQlVariantConnectionDto? ProductVariants);

internal sealed record ShopifyGraphQlVariantsResponse(
    [property: JsonPropertyName("data")] ShopifyGraphQlVariantsDataDto? Data,
    [property: JsonPropertyName("errors")] IReadOnlyList<ShopifyGraphQlError>? Errors);

internal sealed record ShopifyInventorySetRequest(
    [property: JsonPropertyName("location_id")] long LocationId,
    [property: JsonPropertyName("inventory_item_id")] long InventoryItemId,
    [property: JsonPropertyName("available")] long Available);

internal sealed record ShopifyInventoryLevelWebhookDto(
    [property: JsonPropertyName("inventory_item_id")]
    [property: JsonConverter(typeof(FlexibleStringIdConverter))]
    string? InventoryItemId,
    [property: JsonPropertyName("location_id")]
    [property: JsonConverter(typeof(FlexibleStringIdConverter))]
    string? LocationId,
    [property: JsonPropertyName("available")] long? Available,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt);

internal sealed record ShopifyVariantPriceBody(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("price")] string Price);

internal sealed record ShopifyVariantPriceUpdateRequest(
    [property: JsonPropertyName("variant")] ShopifyVariantPriceBody Variant);

internal sealed record ShopifyFulfillmentTrackingInfo(
    [property: JsonPropertyName("company")] string Company,
    [property: JsonPropertyName("number")] string Number);

internal sealed record ShopifyFulfillmentBody(
    [property: JsonPropertyName("notify_customer")] bool NotifyCustomer,
    [property: JsonPropertyName("tracking_info")] ShopifyFulfillmentTrackingInfo TrackingInfo);

internal sealed record ShopifyCreateFulfillmentRequest(
    [property: JsonPropertyName("fulfillment")] ShopifyFulfillmentBody Fulfillment);

internal sealed record ShopifyOAuthTokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("expires_in")] int? ExpiresIn,
    [property: JsonPropertyName("scope")] string? Scope);

[JsonSourceGenerationOptions(NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(ShopifyOrderDto))]
[JsonSerializable(typeof(ShopifyOrdersListResponse))]
[JsonSerializable(typeof(ShopifyProductsListResponse))]
[JsonSerializable(typeof(ShopifyInventorySetRequest))]
[JsonSerializable(typeof(ShopifyInventoryLevelWebhookDto))]
[JsonSerializable(typeof(ShopifyVariantPriceUpdateRequest))]
[JsonSerializable(typeof(ShopifyCreateFulfillmentRequest))]
[JsonSerializable(typeof(ShopifyOAuthTokenResponse))]
[JsonSerializable(typeof(ShopifyGraphQlRequest))]
[JsonSerializable(typeof(ShopifyGraphQlVariantsResponse))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
internal sealed partial class ShopifyJsonContext : JsonSerializerContext;

/// <summary>
/// Reads external Shopify IDs as opaque strings regardless of whether Shopify serializes them
/// as JSON numbers (REST) or quoted strings / GIDs (test webhooks, GraphQL).
/// </summary>
internal sealed class FlexibleStringIdConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => Encoding.UTF8.GetString(reader.ValueSpan),
            JsonTokenType.Null => null,
            _ => throw new JsonException($"Unexpected token {reader.TokenType} when reading external ID."),
        };

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }
}
