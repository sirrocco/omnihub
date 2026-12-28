using Microsoft.AspNetCore.SignalR;
using OmniHub.Catalog.Contracts;
using OmniHub.ControlPlane.Contracts;
using OmniHub.Integrations.Contracts;
using OmniHub.Inventory.Contracts;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Api;

internal static class InternalWorkerEndpoints
{
    public static IEndpointRouteBuilder MapInternalWorkerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/internal/worker").WithTags("InternalWorker").ExcludeFromDescription();

        group.MapPost("/sync-jobs/claim", async (
            ClaimSyncJobRequest req,
            ISyncJobStore jobStore,
            CancellationToken ct) =>
        {
            var cellId = string.IsNullOrWhiteSpace(req.CellId) ? "shared-1" : req.CellId.Trim();
            var claimed = await jobStore.ClaimNextPendingJobAsync(cellId, ct).ConfigureAwait(false);
            return claimed is null ? Results.NoContent() : Results.Ok(claimed);
        });

        group.MapPut("/sync-jobs/{tenantId:guid}/{jobId:guid}/progress", async (
            Guid tenantId,
            Guid jobId,
            UpdateSyncJobProgressBody body,
            ISyncJobStore jobStore,
            IHubContext<OperationsHub> hubContext,
            CancellationToken ct) =>
        {
            var tid = new TenantId(tenantId);
            var updated = await jobStore.UpdateJobProgressAsync(
                new UpdateSyncJobProgressCommand(
                    tid,
                    jobId,
                    body.Status,
                    body.PagesProcessed,
                    body.FetchedCount,
                    body.LinkedCount,
                    body.CreatedSkusCount,
                    body.StockSeededCount,
                    body.UnmatchedCount,
                    body.RetriedOrdersCount,
                    body.AllocatedOrdersCount,
                    body.ErrorMessage,
                    body.UnmatchedListings ?? []),
                ct).ConfigureAwait(false);

            if (updated is null)
            {
                return Results.NotFound();
            }

            await hubContext.Clients
                .Group($"tenant:{tid}")
                .SendAsync("ListingSyncProgress", updated, ct)
                .ConfigureAwait(false);

            return Results.Ok(updated);
        });

        group.MapGet("/accounts/{tenantId:guid}/{channelId}/{accountId}", async (
            Guid tenantId,
            string channelId,
            string accountId,
            IChannelAccountStore accountStore,
            CancellationToken ct) =>
        {
            var resolved = await accountStore.GetResolvedAccountAsync(new TenantId(tenantId), channelId, accountId, ct)
                .ConfigureAwait(false);
            return TypedResults.Ok(resolved);
        });

        group.MapGet("/tenants/{tenantId:guid}/execution-mode", async (
            Guid tenantId,
            ITenantExecutionModeResolver modeResolver,
            CancellationToken ct) =>
        {
            var mode = await modeResolver.GetExecutionModeAsync(new TenantId(tenantId), ct).ConfigureAwait(false);
            return TypedResults.Ok(new TenantExecutionModeResponse(mode.ToString()));
        });

        group.MapPost("/outbox/fetch", async (
            FetchOutboxRequest req,
            IOutboxRelayStore outbox,
            CancellationToken ct) =>
        {
            var cellId = string.IsNullOrWhiteSpace(req.CellId) ? "shared-1" : req.CellId.Trim();
            var events = await outbox.FetchUnpublishedAsync(cellId, req.BatchSize, ct).ConfigureAwait(false);
            return TypedResults.Ok(events);
        });

        group.MapPost("/outbox/ack", async (
            AckOutboxRequest req,
            IOutboxRelayStore outbox,
            CancellationToken ct) =>
        {
            var cellId = string.IsNullOrWhiteSpace(req.CellId) ? "shared-1" : req.CellId.Trim();
            await outbox.MarkPublishedAsync(cellId, req.SeqIds, ct).ConfigureAwait(false);
            return TypedResults.NoContent();
        });

        group.MapPost("/catalog/import-listings", async (
            ImportChannelListingsCommand cmd,
            ICatalogService catalog,
            CancellationToken ct) =>
            TypedResults.Ok(await catalog.ImportChannelListingsAsync(cmd, ct).ConfigureAwait(false)));

        group.MapGet("/catalog/listings-for-sku/{tenantId:guid}/{skuId:guid}", async (
            Guid tenantId,
            Guid skuId,
            ICatalogService catalog,
            CancellationToken ct) =>
            TypedResults.Ok(await catalog.GetListingsForSkuAsync(new TenantId(tenantId), skuId, ct).ConfigureAwait(false)));

        group.MapPost("/inventory/seed-stock", async (
            SeedInitialStockRequest req,
            IInventoryLedger ledger,
            CancellationToken ct) =>
        {
            var existing = await ledger.GetBalanceAsync(req.TenantId, req.WarehouseId, req.SkuId, ct).ConfigureAwait(false);
            if (existing is not null && existing.OnHandQty > 0)
            {
                return TypedResults.Ok(new SeedInitialStockResponse(Seeded: false));
            }

            await ledger.ReceiveAsync(
                new ReceiveInventoryCommand(
                    req.TenantId,
                    req.WarehouseId,
                    req.BinId,
                    req.SkuId,
                    req.Quantity,
                    req.UnitCost,
                    req.Currency,
                    req.IdempotencyKey),
                ct).ConfigureAwait(false);

            return TypedResults.Ok(new SeedInitialStockResponse(Seeded: true));
        });

        group.MapPost("/orders/ingest", async (
            IngestOrderCommand cmd,
            IOrderIntake orders,
            CancellationToken ct) =>
            TypedResults.Ok(await orders.IngestAsync(cmd, ct).ConfigureAwait(false)));

        group.MapPost("/orders/lifecycle", async (
            SyncExternalOrderLifecycleCommand cmd,
            IOrderIntake orders,
            CancellationToken ct) =>
            TypedResults.Ok(await orders.SyncExternalLifecycleAsync(cmd, ct).ConfigureAwait(false)));

        group.MapPost("/orders/retry-unmapped", async (
            RetryChannelOrdersRequest req,
            IOrderIntake orders,
            CancellationToken ct) =>
        {
            var candidates = new List<OrderSummaryDto>();
            if (req.IncludeUnmapped)
            {
                candidates.AddRange(await orders.ListOrdersAsync(req.TenantId, "UNMAPPED", ct).ConfigureAwait(false));
            }

            if (req.IncludeBackordered)
            {
                candidates.AddRange(await orders.ListOrdersAsync(req.TenantId, "BACKORDERED", ct).ConfigureAwait(false));
            }

            var retried = 0;
            var allocated = 0;
            foreach (var order in candidates
                .Where(o => string.Equals(o.ChannelId, req.ChannelId, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(o => o.OrderId))
            {
                retried++;
                var retry = await orders.RetryAllocationAsync(req.TenantId, order.OrderId, ct).ConfigureAwait(false);
                if (retry is not null && string.Equals(retry.Status, "RESERVED", StringComparison.Ordinal))
                {
                    allocated++;
                }
            }

            return TypedResults.Ok(new RetryChannelOrdersResponse(retried, allocated));
        });

        return endpoints;
    }

    private sealed record ClaimSyncJobRequest(string? CellId = "shared-1");

    private sealed record UpdateSyncJobProgressBody(
        string Status,
        int PagesProcessed,
        int FetchedCount,
        int LinkedCount,
        int CreatedSkusCount,
        int StockSeededCount,
        int UnmatchedCount,
        int RetriedOrdersCount,
        int AllocatedOrdersCount,
        string? ErrorMessage,
        IReadOnlyList<UnmatchedSyncListingItem>? UnmatchedListings);

    private sealed record TenantExecutionModeResponse(string ExecutionMode);

    private sealed record FetchOutboxRequest(string? CellId = "shared-1", int BatchSize = 100);

    private sealed record AckOutboxRequest(string? CellId, IReadOnlyList<long> SeqIds);

    private sealed record SeedInitialStockRequest(
        TenantId TenantId,
        Guid WarehouseId,
        Guid BinId,
        Guid SkuId,
        long Quantity,
        decimal UnitCost,
        string Currency,
        string IdempotencyKey);

    private sealed record SeedInitialStockResponse(bool Seeded);

    private sealed record RetryChannelOrdersRequest(
        TenantId TenantId,
        string ChannelId,
        bool IncludeUnmapped,
        bool IncludeBackordered);

    private sealed record RetryChannelOrdersResponse(int RetriedOrdersCount, int AllocatedOrdersCount);
}
