using OmniHub.Platform.Abstractions;

namespace OmniHub.Catalog.Contracts;

public sealed record UpsertSkuCommand(
    TenantId TenantId,
    string SkuCode,
    string Name,
    string? Barcode = null,
    bool IsBundle = false);

public sealed record SkuDto(
    Guid SkuId,
    string SkuCode,
    string Name,
    string? Barcode,
    bool IsBundle);

public sealed record BundleComponentInput(Guid ComponentSkuId, long Quantity);

public sealed record UpsertChannelListingCommand(
    TenantId TenantId,
    string ChannelId,
    string ExternalListingId,
    string ExternalSku,
    Guid SkuId,
    long PackMultiplier = 1,
    decimal Price = 0m,
    string Currency = "USD");

public sealed record ChannelListingDto(
    Guid ListingId,
    string ChannelId,
    string ExternalListingId,
    string ExternalSku,
    Guid SkuId,
    long PackMultiplier,
    decimal Price,
    string Currency);

public sealed record ExternalOrderLineInput(string ExternalSku, long Quantity);

public sealed record ResolvedLeafLine(Guid SkuId, long Quantity);

public sealed record ChannelLineResolutionResult(
    IReadOnlyList<ResolvedLeafLine> LeafLines,
    IReadOnlyList<string> UnmappedExternalSkus)
{
    public bool HasUnmapped => UnmappedExternalSkus.Count > 0;
}

/// <summary>
/// Deep module facade for PIM SKUs, 1-level bundles, and multi-channel SKU-to-listing mappings.
/// </summary>
public interface ICatalogService
{
    Task<SkuDto> UpsertSkuAsync(UpsertSkuCommand command, CancellationToken ct = default);
    Task SetBundleComponentsAsync(TenantId tenantId, Guid bundleSkuId, IReadOnlyList<BundleComponentInput> components, CancellationToken ct = default);
    Task<ChannelListingDto> UpsertChannelListingAsync(UpsertChannelListingCommand command, CancellationToken ct = default);
    Task<ChannelLineResolutionResult> ResolveChannelLinesAsync(TenantId tenantId, string channelId, IReadOnlyList<ExternalOrderLineInput> lines, CancellationToken ct = default);
    Task<IReadOnlyList<ChannelListingDto>> GetListingsForSkuAsync(TenantId tenantId, Guid skuId, CancellationToken ct = default);
    Task<IReadOnlyList<SkuDto>> ListSkusAsync(TenantId tenantId, CancellationToken ct = default);
}
