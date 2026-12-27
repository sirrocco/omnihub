using System.Text.Json.Serialization;

namespace OmniHub.Connectors.Vendure;

internal sealed class VendureOptions
{
    public const string SectionName = "Connectors:Vendure";

    public string AdminApiUrl { get; set; } = "http://localhost:3000/admin-api";
    public bool AllowLocalEndpoints { get; set; } = true;
    public string AdminUsername { get; set; } = string.Empty;
    public string AdminPassword { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = "vendure-webhook-secret";
    public int RateLimitPermitLimit { get; set; } = 30;
    public int RateLimitTokensPerPeriod { get; set; } = 30;
    public int RateLimitReplenishmentSeconds { get; set; } = 1;
}

internal sealed record VendureGraphQlRequest(string Query, Dictionary<string, object?> Variables);

internal sealed record VendureGraphQlError(string Message, VendureGraphQlErrorExtensions? Extensions = null);

internal sealed record VendureGraphQlErrorExtensions(string? Code = null);

internal sealed record VendureOrderVariantDto(string Sku);

internal sealed record VendureOrderLineDto(VendureOrderVariantDto ProductVariant, long Quantity, long UnitPriceWithTax);

internal sealed record VendureOrderDto(string Code, string CurrencyCode, string UpdatedAt, IReadOnlyList<VendureOrderLineDto> Lines);

internal sealed record VendureOrdersListDto(IReadOnlyList<VendureOrderDto> Items);

internal sealed record VendureOrdersDataDto(VendureOrdersListDto Orders);

internal sealed record VendureOrdersResponse(VendureOrdersDataDto? Data, IReadOnlyList<VendureGraphQlError>? Errors);

internal sealed record VendureCatalogVariantDto(
    string Id,
    string Sku,
    string Name,
    long PriceWithTax,
    string CurrencyCode,
    long StockOnHand);

internal sealed record VendureCatalogVariantsListDto(
    int TotalItems,
    IReadOnlyList<VendureCatalogVariantDto> Items);

internal sealed record VendureCatalogVariantsDataDto(VendureCatalogVariantsListDto ProductVariants);

internal sealed record VendureCatalogVariantsResponse(
    VendureCatalogVariantsDataDto? Data,
    IReadOnlyList<VendureGraphQlError>? Errors);

internal sealed record VendureMutationResponse(IReadOnlyList<VendureGraphQlError>? Errors);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(VendureGraphQlRequest))]
[JsonSerializable(typeof(VendureOrderDto))]
[JsonSerializable(typeof(VendureOrdersResponse))]
[JsonSerializable(typeof(VendureCatalogVariantsResponse))]
[JsonSerializable(typeof(VendureMutationResponse))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
internal sealed partial class VendureJsonContext : JsonSerializerContext;
