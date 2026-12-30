using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.Inventory.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Inventory.Module;

public static class InventoryModule
{
    public static IServiceCollection AddInventoryModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IOperationContext, DefaultOperationContext>();
        services.AddDataPlaneMigrations(typeof(InventoryModule).Assembly);
        services.AddScoped<IInventoryLedger, InventoryLedger>();
        services.AddSingleton<IOutboxRelayStore, OutboxRelayStore>();
        return services;
    }

    public static IEndpointRouteBuilder MapInventoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/inventory")
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.InventoryWrite))
            .WithMetadata(OperationRiskMetadata.KeyedIdempotentReversibleWrite);

        group.MapPost("/receive", async (ReceiveRequest req, ITenantContext tenant, IInventoryLedger ledger, CancellationToken ct) =>
        {
            await ledger.ReceiveAsync(
                new ReceiveInventoryCommand(
                    tenant.TenantId,
                    req.WarehouseId,
                    req.BinId,
                    req.SkuId,
                    req.Quantity,
                    req.UnitCost,
                    req.Currency,
                    req.IdempotencyKey,
                    req.BatchNumber,
                    req.ExpiryDate,
                    req.PurchaseOrderId), ct).ConfigureAwait(false);
            return TypedResults.NoContent();
        });

        group.MapPost("/adjust", async (AdjustRequest req, ITenantContext tenant, IInventoryLedger ledger, CancellationToken ct) =>
        {
            await ledger.AdjustAsync(
                new AdjustInventoryCommand(
                    tenant.TenantId,
                    req.WarehouseId,
                    req.SkuId,
                    req.DeltaQuantity,
                    req.Reason,
                    req.IdempotencyKey), ct).ConfigureAwait(false);
            return TypedResults.NoContent();
        });

        group.MapPost("/returns", async (RestockReturnRequest req, ITenantContext tenant, IInventoryLedger ledger, CancellationToken ct) =>
        {
            var result = await ledger.RestockReturnAsync(
                new RestockReturnCommand(
                    tenant.TenantId,
                    req.OrderId,
                    req.WarehouseId,
                    req.BinId,
                    req.SkuId,
                    req.Quantity,
                    req.UnitCost,
                    req.Currency,
                    req.Condition,
                    req.IdempotencyKey), ct).ConfigureAwait(false);
            return TypedResults.Ok(result);
        });

        group.MapGet("/summary", async (ITenantContext tenant, IInventoryLedger ledger, CancellationToken ct) =>
            TypedResults.Ok(await ledger.GetSummaryAsync(tenant.TenantId, ct).ConfigureAwait(false)))
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.InventoryRead))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapGet("/balances", async (
            string? filter,
            int? limit,
            int? offset,
            ITenantContext tenant,
            IInventoryLedger ledger,
            CancellationToken ct) =>
            TypedResults.Ok(await ledger.ListBalancesAsync(tenant.TenantId, filter, limit ?? 100, offset ?? 0, ct).ConfigureAwait(false)))
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.InventoryRead))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapGet("/ledger", async (
            Guid? skuId,
            Guid? referenceId,
            int? limit,
            ITenantContext tenant,
            IInventoryLedger ledger,
            CancellationToken ct) =>
            TypedResults.Ok(await ledger.ListLedgerEntriesAsync(tenant.TenantId, skuId, limit ?? 100, referenceId, ct).ConfigureAwait(false)))
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.InventoryRead))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapGet("/balances/{warehouseId:guid}/{skuId:guid}", async (
            Guid warehouseId,
            Guid skuId,
            ITenantContext tenant,
            IInventoryLedger ledger,
            CancellationToken ct) =>
        {
            var balance = await ledger.GetBalanceAsync(tenant.TenantId, warehouseId, skuId, ct).ConfigureAwait(false);
            return balance is null ? Results.NotFound() : TypedResults.Ok(balance);
        })
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.InventoryRead))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        return endpoints;
    }

    private sealed record ReceiveRequest(
        Guid WarehouseId,
        Guid BinId,
        Guid SkuId,
        long Quantity,
        decimal UnitCost,
        string Currency,
        string IdempotencyKey,
        string? BatchNumber = null,
        DateOnly? ExpiryDate = null,
        Guid? PurchaseOrderId = null);

    private sealed record AdjustRequest(
        Guid WarehouseId,
        Guid SkuId,
        long DeltaQuantity,
        string Reason,
        string IdempotencyKey);

    private sealed record RestockReturnRequest(
        Guid OrderId,
        Guid WarehouseId,
        Guid BinId,
        Guid SkuId,
        long Quantity,
        decimal UnitCost,
        string Currency,
        ReturnCondition Condition,
        string IdempotencyKey);
}
