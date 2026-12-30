using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;
using OmniHub.Shipping.Contracts;

namespace OmniHub.Shipping.Module;

public static class ShippingModule
{
    public static IServiceCollection AddShippingModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDataPlaneMigrations(typeof(ShippingModule).Assembly);
        services.AddScoped<ShippingService>();
        services.AddScoped<IShippingService>(sp => sp.GetRequiredService<ShippingService>());
        services.AddScoped<IShipmentWorkerStore>(sp => sp.GetRequiredService<ShippingService>());
        return services;
    }

    public static IEndpointRouteBuilder MapShippingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/shipments")
            .WithTags("Shipping")
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.OrdersPack))
            .WithMetadata(OperationRiskMetadata.KeyedIdempotentExternalSideEffect);

        group.MapGet("/", async (Guid? orderId, ITenantContext tenant, IShippingService shipping, CancellationToken ct) =>
            TypedResults.Ok(await shipping.ListShipmentsAsync(tenant.TenantId, orderId, ct).ConfigureAwait(false)))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapGet("/{shipmentId:guid}", async (Guid shipmentId, ITenantContext tenant, IShippingService shipping, CancellationToken ct) =>
        {
            var shipment = await shipping.GetShipmentAsync(tenant.TenantId, shipmentId, ct).ConfigureAwait(false);
            return shipment is null ? Results.NotFound() : TypedResults.Ok(shipment);
        }).WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapPost("/", async (CreateShipmentRequest req, ITenantContext tenant, IShippingService shipping, CancellationToken ct) =>
        {
            var shipment = await shipping.CreateShipmentAsync(
                new CreateShipmentCommand(
                    tenant.TenantId,
                    req.OrderId,
                    req.CarrierCode,
                    req.ChannelAccountId ?? "default",
                    req.IdempotencyKey,
                    req.ServiceCode ?? "STANDARD",
                    req.LabelFormat ?? "PDF",
                    req.LabelPaperSize ?? "A6",
                    req.CashOnDeliveryAmount,
                    req.Currency,
                    req.PickupPointId,
                    req.Notes,
                    req.Parcels,
                    req.SenderOverride), ct).ConfigureAwait(false);

            return Results.Created($"/api/shipments/{shipment.ShipmentId:D}", shipment);
        });

        group.MapPost("/{shipmentId:guid}/cancel", async (Guid shipmentId, ITenantContext tenant, IShippingService shipping, CancellationToken ct) =>
        {
            var shipment = await shipping.RequestCancellationAsync(tenant.TenantId, shipmentId, ct).ConfigureAwait(false);
            return shipment is null ? Results.NotFound() : Results.Ok(shipment);
        }).WithMetadata(OperationRiskMetadata.NaturallyIdempotentExternalSideEffect);

        group.MapGet("/{shipmentId:guid}/label", async (Guid shipmentId, ITenantContext tenant, IShippingService shipping, CancellationToken ct) =>
        {
            var file = await shipping.GetLabelFileAsync(tenant.TenantId, shipmentId, ct).ConfigureAwait(false);
            if (file is null)
            {
                return Results.NotFound();
            }

            return Results.File(file.Payload, file.ContentType, file.FileName);
        }).WithMetadata(OperationRiskMetadata.ReadOnly);

        return endpoints;
    }

    private sealed record CreateShipmentRequest(
        Guid OrderId,
        string CarrierCode,
        string IdempotencyKey,
        string? ChannelAccountId = "default",
        string? ServiceCode = "STANDARD",
        string? LabelFormat = "PDF",
        string? LabelPaperSize = "A6",
        decimal? CashOnDeliveryAmount = null,
        string? Currency = null,
        string? PickupPointId = null,
        string? Notes = null,
        IReadOnlyList<ShipmentParcelInput>? Parcels = null,
        ShipmentSenderOverrideInput? SenderOverride = null);
}
