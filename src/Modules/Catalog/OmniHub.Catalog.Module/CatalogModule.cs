using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.Catalog.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Catalog.Module;

public static class CatalogModule
{
    public static IServiceCollection AddCatalogModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDataPlaneMigrations(typeof(CatalogModule).Assembly);
        services.AddScoped<ICatalogService, CatalogService>();
        return services;
    }

    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/catalog")
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.CatalogWrite))
            .WithMetadata(OperationRiskMetadata.NaturallyIdempotentReversibleWrite);

        group.MapGet("/skus", async (ITenantContext tenant, ICatalogService catalog, CancellationToken ct) =>
            TypedResults.Ok(await catalog.ListSkusAsync(tenant.TenantId, ct).ConfigureAwait(false)))
            .WithMetadata(RequiredPermissionMetadata.AnyTenantMember)
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapPost("/skus", async (CreateSkuRequest req, ITenantContext tenant, ICatalogService catalog, CancellationToken ct) =>
        {
            var sku = await catalog.UpsertSkuAsync(
                new UpsertSkuCommand(tenant.TenantId, req.SkuCode, req.Name, req.Barcode, req.IsBundle), ct).ConfigureAwait(false);
            return TypedResults.Ok(sku);
        });

        group.MapPut("/bundles/{bundleSkuId:guid}/components", async (
            Guid bundleSkuId,
            IReadOnlyList<BundleComponentInput> components,
            ITenantContext tenant,
            ICatalogService catalog,
            CancellationToken ct) =>
        {
            await catalog.SetBundleComponentsAsync(tenant.TenantId, bundleSkuId, components, ct).ConfigureAwait(false);
            return TypedResults.NoContent();
        });

        group.MapPost("/listings", async (CreateListingRequest req, ITenantContext tenant, ICatalogService catalog, CancellationToken ct) =>
        {
            var listing = await catalog.UpsertChannelListingAsync(
                new UpsertChannelListingCommand(
                    tenant.TenantId,
                    req.ChannelId,
                    req.ExternalListingId,
                    req.ExternalSku,
                    req.SkuId,
                    req.PackMultiplier,
                    req.Price,
                    req.Currency,
                    req.ChannelAccountId ?? "default"), ct).ConfigureAwait(false);
            return TypedResults.Ok(listing);
        });

        return endpoints;
    }

    private sealed record CreateSkuRequest(string SkuCode, string Name, string? Barcode = null, bool IsBundle = false);

    private sealed record CreateListingRequest(
        string ChannelId,
        string ExternalListingId,
        string ExternalSku,
        Guid SkuId,
        long PackMultiplier = 1,
        decimal Price = 0m,
        string Currency = "USD",
        string? ChannelAccountId = null);
}
