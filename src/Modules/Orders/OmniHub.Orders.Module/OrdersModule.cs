using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Orders.Module;

public static class OrdersModule
{
    public static IServiceCollection AddOrdersModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDataPlaneMigrations(typeof(OrdersModule).Assembly);
        services.AddScoped<IOrderIntake, OrderIntakeService>();
        return services;
    }

    public static IEndpointRouteBuilder MapOrdersEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/orders")
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.OrdersWrite))
            .WithMetadata(OperationRiskMetadata.ReversibleWrite);

        group.MapGet("/", async (string? status, ITenantContext tenant, IOrderIntake orders, CancellationToken ct) =>
            TypedResults.Ok(await orders.ListOrdersAsync(tenant.TenantId, status, ct).ConfigureAwait(false)))
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.OrdersRead))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapGet("/{orderId:guid}", async (Guid orderId, ITenantContext tenant, IOrderIntake orders, CancellationToken ct) =>
        {
            var detail = await orders.GetOrderAsync(tenant.TenantId, orderId, ct).ConfigureAwait(false);
            return detail is null ? Results.NotFound() : TypedResults.Ok(detail);
        })
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.OrdersRead))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapPost("/ingest", async (IngestOrderRequest req, ITenantContext tenant, IOrderIntake orders, CancellationToken ct) =>
        {
            var result = await orders.IngestAsync(
                new IngestOrderCommand(tenant.TenantId, req.ChannelId, req.ExternalOrderId, req.WarehouseId, req.Lines), ct)
                .ConfigureAwait(false);
            return TypedResults.Ok(result);
        }).WithMetadata(OperationRiskMetadata.NaturallyIdempotentReversibleWrite);

        group.MapPost("/{orderId:guid}/retry-allocation", async (
            Guid orderId,
            ITenantContext tenant,
            IOrderIntake orders,
            CancellationToken ct) =>
        {
            var result = await orders.RetryAllocationAsync(tenant.TenantId, orderId, ct).ConfigureAwait(false);
            return result is null ? Results.NotFound() : TypedResults.Ok(result);
        }).WithMetadata(OperationRiskMetadata.NaturallyIdempotentReversibleWrite);

        group.MapPost("/{orderId:guid}/pick", async (
            Guid orderId,
            PickLineRequest req,
            ITenantContext tenant,
            IOrderIntake orders,
            CancellationToken ct) =>
        {
            var result = await orders.CommitPickLineAsync(
                new CommitOrderPickCommand(tenant.TenantId, orderId, req.BinId, req.SkuId, req.Quantity, req.IdempotencyKey, req.UseFefo), ct)
                .ConfigureAwait(false);
            return TypedResults.Ok(result);
        })
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.OrdersPack))
            .WithMetadata(OperationRiskMetadata.KeyedIdempotentReversibleWrite);

        group.MapPost("/{orderId:guid}/cancel", async (
            Guid orderId,
            CancelOrderRequest req,
            ITenantContext tenant,
            IOrderIntake orders,
            CancellationToken ct) =>
        {
            await orders.CancelAsync(tenant.TenantId, orderId, req.IdempotencyKey, ct).ConfigureAwait(false);
            return TypedResults.NoContent();
        }).WithMetadata(OperationRiskMetadata.KeyedIdempotentReversibleWrite);

        group.MapPost("/{orderId:guid}/shipment", async (
            Guid orderId,
            AttachShipmentRequest req,
            ITenantContext tenant,
            IOrderIntake orders,
            CancellationToken ct) =>
        {
            await orders.AttachShipmentAsync(tenant.TenantId, orderId, req.CarrierCode, req.TrackingNumber, ct).ConfigureAwait(false);
            return TypedResults.NoContent();
        })
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.OrdersPack))
            .WithMetadata(OperationRiskMetadata.ReversibleWrite);

        group.MapPost("/batch-pick-list", async (
            BatchPickListRequest req,
            ITenantContext tenant,
            IOrderIntake orders,
            CancellationToken ct) =>
            TypedResults.Ok(await orders.GenerateBatchPickListAsync(tenant.TenantId, req.OrderIds, ct).ConfigureAwait(false)))
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.OrdersPack))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapPost("/bulk-status", async (
            BulkStatusRequest req,
            ITenantContext tenant,
            IOrderIntake orders,
            CancellationToken ct) =>
        {
            var updated = await orders.BulkUpdateStatusAsync(tenant.TenantId, req.OrderIds, req.TargetStatus, ct).ConfigureAwait(false);
            return TypedResults.Ok(new { updated });
        });

        return endpoints;
    }

    private sealed record IngestOrderRequest(
        string ChannelId,
        string ExternalOrderId,
        Guid WarehouseId,
        IReadOnlyList<IngestOrderLine> Lines);

    private sealed record PickLineRequest(Guid BinId, Guid SkuId, long Quantity, string IdempotencyKey, bool UseFefo = false);

    private sealed record CancelOrderRequest(string IdempotencyKey);

    private sealed record AttachShipmentRequest(string CarrierCode, string TrackingNumber);

    private sealed record BatchPickListRequest(IReadOnlyList<Guid> OrderIds);

    private sealed record BulkStatusRequest(IReadOnlyList<Guid> OrderIds, string TargetStatus);
}
