using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using OmniHub.Catalog.Contracts;
using OmniHub.Connectors.Sdk;
using OmniHub.Inventory.Contracts;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Api.Integrations;

internal sealed record ListingSyncJobSnapshot(
    Guid JobId,
    string ChannelId,
    string AccountId,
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
    IReadOnlyList<UnmatchedChannelListingDto> UnmatchedListings,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt);

internal sealed partial class ListingSyncJobService(
    IServiceScopeFactory scopeFactory,
    IHubContext<OperationsHub> hubContext,
    ILogger<ListingSyncJobService> logger,
    TimeProvider timeProvider)
{
    private const int MaxSyncPages = 200;
    private const int MaxReturnedUnmatched = 100;
    private static readonly Guid DefaultWarehouseId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid DefaultBinId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly ConcurrentDictionary<Guid, JobEntry> _jobs = new();

    public ListingSyncJobSnapshot StartJob(
        TenantId tenantId,
        string channelId,
        string accountId,
        bool createMissingSkus,
        bool importInitialStock,
        bool retryUnmappedOrders)
    {
        PruneOldJobs();

        var jobId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var initial = new ListingSyncJobSnapshot(
            jobId,
            channelId,
            accountId,
            Status: "Running",
            PagesProcessed: 0,
            FetchedCount: 0,
            LinkedCount: 0,
            CreatedSkusCount: 0,
            StockSeededCount: 0,
            UnmatchedCount: 0,
            RetriedOrdersCount: 0,
            AllocatedOrdersCount: 0,
            ErrorMessage: null,
            UnmatchedListings: [],
            StartedAt: now,
            CompletedAt: null);

        var entry = new JobEntry(tenantId, initial);
        _jobs[jobId] = entry;

        _ = Task.Run(() => RunJobAsync(entry, createMissingSkus, importInitialStock, retryUnmappedOrders));
        return initial;
    }

    public ListingSyncJobSnapshot? GetJob(TenantId tenantId, Guid jobId)
    {
        if (_jobs.TryGetValue(jobId, out var entry) && entry.TenantId == tenantId)
        {
            return entry.Snapshot;
        }

        return null;
    }

    private async Task RunJobAsync(JobEntry entry, bool createMissingSkus, bool importInitialStock, bool retryUnmappedOrders)
    {
        var tenantId = entry.TenantId;
        var channelId = entry.Snapshot.ChannelId;
        var accountId = entry.Snapshot.AccountId;

        var pagesProcessed = 0;
        var fetchedTotal = 0;
        var linkedTotal = 0;
        var createdSkusTotal = 0;
        var stockSeededTotal = 0;
        var unmatchedTotal = 0;
        var unmatchedSample = new List<UnmatchedChannelListingDto>();

        try
        {
            using var scope = scopeFactory.CreateScope();
            var providers = scope.ServiceProvider.GetRequiredService<IEnumerable<IListingCatalogProvider>>();
            var catalog = scope.ServiceProvider.GetRequiredService<ICatalogService>();
            var inventoryLedger = scope.ServiceProvider.GetRequiredService<IInventoryLedger>();
            var orderIntake = scope.ServiceProvider.GetRequiredService<IOrderIntake>();

            var provider = providers.FirstOrDefault(p =>
                string.Equals(p.ChannelId, channelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ConnectorOperationException($"Channel '{channelId}' does not support automated listing sync.");

            SyncCursor? cursor = null;

            for (var pageIndex = 0; pageIndex < MaxSyncPages; pageIndex++)
            {
                var page = await provider.FetchListingsPageAsync(tenantId, accountId, cursor, CancellationToken.None)
                    .ConfigureAwait(false);

                var inputs = page.Listings
                    .Select(item => new ImportedChannelListingInput(
                        item.ExternalListingId,
                        item.ExternalSku,
                        item.Title,
                        item.Price,
                        item.Currency))
                    .ToArray();

                // Commit each page immediately so large catalogs (thousands of SKUs) persist incrementally.
                var pageResult = await catalog.ImportChannelListingsAsync(
                    new ImportChannelListingsCommand(tenantId, provider.ChannelId, inputs, createMissingSkus),
                    CancellationToken.None).ConfigureAwait(false);

                // Optional idempotent onboarding stock seed through the append-only InventoryLedger (ADR-002).
                if (importInitialStock && pageResult.LinkedListings is { Count: > 0 })
                {
                    var listingBySku = page.Listings
                        .Where(l => !string.IsNullOrWhiteSpace(l.ExternalSku) && l.ChannelStock is > 0)
                        .GroupBy(l => l.ExternalSku.Trim(), StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                    foreach (var linked in pageResult.LinkedListings)
                    {
                        if (!listingBySku.TryGetValue(linked.ExternalSku, out var channelItem) || channelItem.ChannelStock is not > 0)
                        {
                            continue;
                        }

                        var existingBalance = await inventoryLedger
                            .GetBalanceAsync(tenantId, DefaultWarehouseId, linked.SkuId, CancellationToken.None)
                            .ConfigureAwait(false);

                        if (existingBalance is not null && existingBalance.OnHandQty > 0)
                        {
                            continue;
                        }

                        var currency = !string.IsNullOrWhiteSpace(channelItem.Currency) && channelItem.Currency.Trim().Length == 3
                            ? channelItem.Currency.Trim().ToUpperInvariant()
                            : "USD";

                        await inventoryLedger.ReceiveAsync(
                            new ReceiveInventoryCommand(
                                tenantId,
                                DefaultWarehouseId,
                                DefaultBinId,
                                linked.SkuId,
                                channelItem.ChannelStock.Value,
                                Math.Max(0m, channelItem.Price),
                                currency,
                                IdempotencyKey: $"initial-stock:{provider.ChannelId}:{accountId}:{linked.SkuId}"),
                            CancellationToken.None).ConfigureAwait(false);

                        stockSeededTotal++;
                    }
                }

                pagesProcessed++;
                fetchedTotal += pageResult.FetchedCount;
                linkedTotal += pageResult.LinkedCount;
                createdSkusTotal += pageResult.CreatedSkusCount;
                unmatchedTotal += pageResult.UnmatchedListings.Count;

                if (unmatchedSample.Count < MaxReturnedUnmatched && pageResult.UnmatchedListings.Count > 0)
                {
                    var remaining = MaxReturnedUnmatched - unmatchedSample.Count;
                    unmatchedSample.AddRange(pageResult.UnmatchedListings.Take(remaining));
                }

                entry.Snapshot = entry.Snapshot with
                {
                    PagesProcessed = pagesProcessed,
                    FetchedCount = fetchedTotal,
                    LinkedCount = linkedTotal,
                    CreatedSkusCount = createdSkusTotal,
                    StockSeededCount = stockSeededTotal,
                    UnmatchedCount = unmatchedTotal,
                    UnmatchedListings = [.. unmatchedSample],
                };

                await PublishProgressAsync(tenantId, entry.Snapshot).ConfigureAwait(false);

                if (page.NextCursor is null)
                {
                    break;
                }

                cursor = page.NextCursor;
            }

            var retriedOrders = 0;
            var allocatedOrders = 0;

            if (retryUnmappedOrders && (linkedTotal > 0 || stockSeededTotal > 0))
            {
                var candidates = new List<OrderSummaryDto>();
                if (linkedTotal > 0)
                {
                    candidates.AddRange(await orderIntake.ListOrdersAsync(tenantId, "UNMAPPED", CancellationToken.None).ConfigureAwait(false));
                }

                if (stockSeededTotal > 0)
                {
                    candidates.AddRange(await orderIntake.ListOrdersAsync(tenantId, "BACKORDERED", CancellationToken.None).ConfigureAwait(false));
                }

                foreach (var order in candidates
                    .Where(o => string.Equals(o.ChannelId, channelId, StringComparison.OrdinalIgnoreCase))
                    .DistinctBy(o => o.OrderId))
                {
                    retriedOrders++;
                    var retry = await orderIntake.RetryAllocationAsync(tenantId, order.OrderId, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (retry is not null && string.Equals(retry.Status, "RESERVED", StringComparison.Ordinal))
                    {
                        allocatedOrders++;
                    }
                }
            }

            entry.Snapshot = entry.Snapshot with
            {
                Status = "Completed",
                RetriedOrdersCount = retriedOrders,
                AllocatedOrdersCount = allocatedOrders,
                CompletedAt = timeProvider.GetUtcNow(),
            };

            LogSyncCompleted(logger, tenantId, channelId, accountId, pagesProcessed, fetchedTotal, linkedTotal, createdSkusTotal, unmatchedTotal);

            await PublishProgressAsync(tenantId, entry.Snapshot).ConfigureAwait(false);
        }
        catch (ConnectorOperationException ex)
        {
            LogSyncConnectorFailed(logger, tenantId, channelId, accountId, pagesProcessed, ex.Message);

            entry.Snapshot = entry.Snapshot with
            {
                Status = "Failed",
                ErrorMessage = ex.Message,
                CompletedAt = timeProvider.GetUtcNow(),
            };

            await PublishProgressAsync(tenantId, entry.Snapshot).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogSyncUnexpectedError(logger, ex, tenantId, channelId, accountId, pagesProcessed);

            entry.Snapshot = entry.Snapshot with
            {
                Status = "Failed",
                ErrorMessage = "Listing sync failed due to an unexpected error. Check Aspire Dashboard logs for details.",
                CompletedAt = timeProvider.GetUtcNow(),
            };

            await PublishProgressAsync(tenantId, entry.Snapshot).ConfigureAwait(false);
        }
    }

    private Task PublishProgressAsync(TenantId tenantId, ListingSyncJobSnapshot snapshot) =>
        hubContext.Clients.Group($"tenant:{tenantId}").SendAsync("ListingSyncProgress", snapshot);

    private void PruneOldJobs()
    {
        var cutoff = timeProvider.GetUtcNow().AddHours(-1);
        foreach (var (id, entry) in _jobs)
        {
            if (entry.Snapshot.CompletedAt is { } done && done < cutoff)
            {
                _jobs.TryRemove(id, out _);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Listing sync completed for TenantId={TenantId} Channel={ChannelId} Account={AccountId} Pages={Pages} Fetched={Fetched} Linked={Linked} CreatedSkus={CreatedSkus} Unmatched={Unmatched}")]
    private static partial void LogSyncCompleted(
        ILogger logger, TenantId tenantId, string channelId, string accountId,
        int pages, int fetched, int linked, int createdSkus, int unmatched);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Listing sync failed for TenantId={TenantId} Channel={ChannelId} Account={AccountId} Pages={Pages}: {SafeMessage}")]
    private static partial void LogSyncConnectorFailed(
        ILogger logger, TenantId tenantId, string channelId, string accountId, int pages, string safeMessage);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Unexpected error during listing sync for TenantId={TenantId} Channel={ChannelId} Account={AccountId} Pages={Pages}")]
    private static partial void LogSyncUnexpectedError(
        ILogger logger, Exception ex, TenantId tenantId, string channelId, string accountId, int pages);

    private sealed class JobEntry(TenantId tenantId, ListingSyncJobSnapshot snapshot)
    {
        public TenantId TenantId { get; } = tenantId;
        public volatile ListingSyncJobSnapshot Snapshot = snapshot;
    }
}
