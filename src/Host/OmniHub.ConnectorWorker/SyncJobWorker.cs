using OmniHub.Catalog.Contracts;
using OmniHub.Connectors.Sdk;
using OmniHub.Integrations.Contracts;
using OmniHub.Orders.Contracts;

namespace OmniHub.ConnectorWorker;

internal sealed partial class SyncJobWorker(
    IServiceScopeFactory scopeFactory,
    CoreApiClient coreApi,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<SyncJobWorker> logger) : BackgroundService
{
    private const int MaxSyncPages = 200;
    private const int MaxReturnedUnmatched = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cellId = configuration["Worker:CellId"] ?? "shared-1";
        var pollDelay = TimeSpan.FromSeconds(configuration.GetValue("Worker:SyncPollSeconds", 2));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var job = await coreApi.ClaimNextPendingJobAsync(cellId, stoppingToken).ConfigureAwait(false);
                if (job is null)
                {
                    await Task.Delay(pollDelay, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                if (string.Equals(job.JobType, "ORDER_SYNC", StringComparison.Ordinal))
                {
                    await ExecuteOrderSyncAsync(job, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await ExecuteListingSyncAsync(job, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogPollError(logger, ex);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ExecuteListingSyncAsync(ClaimedSyncJobDto job, CancellationToken ct)
    {
        var pagesProcessed = 0;
        var fetchedTotal = 0;
        var linkedTotal = 0;
        var createdSkusTotal = 0;
        var stockSeededTotal = 0;
        var unmatchedTotal = 0;
        var unmatchedSample = new List<UnmatchedSyncListingItem>();

        try
        {
            using var scope = scopeFactory.CreateScope();
            var providers = scope.ServiceProvider.GetRequiredService<IEnumerable<IListingCatalogProvider>>();
            var provider = providers.FirstOrDefault(p =>
                string.Equals(p.ChannelId, job.ChannelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ConnectorOperationException($"Channel '{job.ChannelId}' does not support automated listing sync.");

            SyncCursor? cursor = null;

            for (var pageIndex = 0; pageIndex < MaxSyncPages; pageIndex++)
            {
                var page = await provider.FetchListingsPageAsync(job.TenantId, job.AccountId, cursor, ct).ConfigureAwait(false);

                var inputs = page.Listings
                    .Select(item => new ImportedChannelListingInput(
                        item.ExternalListingId,
                        item.ExternalSku,
                        item.Title,
                        item.Price,
                        item.Currency))
                    .ToArray();

                var pageResult = await coreApi.ImportChannelListingsAsync(
                    new ImportChannelListingsCommand(
                        job.TenantId,
                        provider.ChannelId,
                        inputs,
                        job.CreateMissingSkus,
                        job.AccountId),
                    ct).ConfigureAwait(false);

                if (job.ImportInitialStock && pageResult.LinkedListings is { Count: > 0 })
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

                        var currency = !string.IsNullOrWhiteSpace(channelItem.Currency) && channelItem.Currency.Trim().Length == 3
                            ? channelItem.Currency.Trim().ToUpperInvariant()
                            : "USD";

                        var seeded = await coreApi.SeedInitialStockAsync(
                            job.TenantId,
                            job.WarehouseId,
                            job.BinId,
                            linked.SkuId,
                            channelItem.ChannelStock.Value,
                            Math.Max(0m, channelItem.Price),
                            currency,
                            idempotencyKey: $"initial-stock:{provider.ChannelId}:{job.AccountId}:{linked.SkuId}",
                            ct).ConfigureAwait(false);

                        if (seeded)
                        {
                            stockSeededTotal++;
                        }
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
                    unmatchedSample.AddRange(pageResult.UnmatchedListings
                        .Take(remaining)
                        .Select(u => new UnmatchedSyncListingItem(u.ExternalListingId, u.ExternalSku, u.Title, u.Price, u.Currency)));
                }

                await coreApi.UpdateSyncJobProgressAsync(
                    new UpdateSyncJobProgressCommand(
                        job.TenantId,
                        job.JobId,
                        Status: "Running",
                        pagesProcessed,
                        fetchedTotal,
                        linkedTotal,
                        createdSkusTotal,
                        stockSeededTotal,
                        unmatchedTotal,
                        RetriedOrdersCount: 0,
                        AllocatedOrdersCount: 0,
                        ErrorMessage: null,
                        unmatchedSample),
                    ct).ConfigureAwait(false);

                if (page.NextCursor is null)
                {
                    break;
                }

                cursor = page.NextCursor;
            }

            var retriedOrders = 0;
            var allocatedOrders = 0;

            if (job.RetryUnmappedOrders && (linkedTotal > 0 || stockSeededTotal > 0))
            {
                (retriedOrders, allocatedOrders) = await coreApi.RetryChannelOrdersAsync(
                    job.TenantId,
                    job.ChannelId,
                    includeUnmapped: linkedTotal > 0,
                    includeBackordered: stockSeededTotal > 0,
                    ct).ConfigureAwait(false);
            }

            await coreApi.UpdateSyncJobProgressAsync(
                new UpdateSyncJobProgressCommand(
                    job.TenantId,
                    job.JobId,
                    Status: "Completed",
                    pagesProcessed,
                    fetchedTotal,
                    linkedTotal,
                    createdSkusTotal,
                    stockSeededTotal,
                    unmatchedTotal,
                    retriedOrders,
                    allocatedOrders,
                    ErrorMessage: null,
                    unmatchedSample),
                ct).ConfigureAwait(false);
        }
        catch (ConnectorOperationException ex)
        {
            await coreApi.UpdateSyncJobProgressAsync(
                new UpdateSyncJobProgressCommand(
                    job.TenantId,
                    job.JobId,
                    Status: "Failed",
                    pagesProcessed,
                    fetchedTotal,
                    linkedTotal,
                    createdSkusTotal,
                    stockSeededTotal,
                    unmatchedTotal,
                    0,
                    0,
                    ErrorMessage: ex.Message,
                    unmatchedSample),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogJobError(logger, ex, job.JobId, job.ChannelId);
            await coreApi.UpdateSyncJobProgressAsync(
                new UpdateSyncJobProgressCommand(
                    job.TenantId,
                    job.JobId,
                    Status: "Failed",
                    pagesProcessed,
                    fetchedTotal,
                    linkedTotal,
                    createdSkusTotal,
                    stockSeededTotal,
                    unmatchedTotal,
                    0,
                    0,
                    ErrorMessage: "Sync job failed due to an unexpected error.",
                    unmatchedSample),
                ct).ConfigureAwait(false);
        }
    }

    private async Task ExecuteOrderSyncAsync(ClaimedSyncJobDto job, CancellationToken ct)
    {
        var pagesProcessed = 0;
        var fetchedTotal = 0;
        var allocatedTotal = 0;

        try
        {
            using var scope = scopeFactory.CreateScope();
            var providers = scope.ServiceProvider.GetRequiredService<IEnumerable<IOrderProvider>>();
            var provider = providers.FirstOrDefault(p =>
                string.Equals(p.ChannelId, job.ChannelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ConnectorOperationException($"Channel '{job.ChannelId}' does not support order polling.");

            var since = string.IsNullOrWhiteSpace(job.SinceIso)
                ? timeProvider.GetUtcNow().AddHours(-24).ToString("O")
                : job.SinceIso;

            var cursor = new SyncCursor(since);

            for (var pageIndex = 0; pageIndex < 100; pageIndex++)
            {
                var page = await provider.PollOrdersSinceAsync(job.TenantId, job.AccountId, cursor, ct).ConfigureAwait(false);
                if (page.Orders.Count == 0)
                {
                    break;
                }

                pagesProcessed++;
                fetchedTotal += page.Orders.Count;

                foreach (var order in page.Orders)
                {
                    var result = await coreApi.IngestOrderAsync(
                        CanonicalOrderMapping.ToIngestCommand(order, job.AccountId, job.WarehouseId),
                        ct).ConfigureAwait(false);

                    var finalStatus = result.Status;
                    if (result.AlreadyIngested || order.IsCancelled || order.IsFulfilled)
                    {
                        var lifecycle = await coreApi.SyncOrderLifecycleAsync(
                            CanonicalOrderMapping.ToLifecycleCommand(order, job.AccountId),
                            ct).ConfigureAwait(false);
                        if (lifecycle.Status is not null)
                        {
                            finalStatus = lifecycle.Status;
                        }
                    }

                    if (string.Equals(finalStatus, "RESERVED", StringComparison.Ordinal))
                    {
                        allocatedTotal++;
                    }
                }

                if (string.Equals(page.NextCursor.Value, cursor.Value, StringComparison.Ordinal))
                {
                    break;
                }

                cursor = page.NextCursor;
            }

            await coreApi.UpdateSyncJobProgressAsync(
                new UpdateSyncJobProgressCommand(
                    job.TenantId,
                    job.JobId,
                    Status: "Completed",
                    pagesProcessed,
                    fetchedTotal,
                    LinkedCount: 0,
                    CreatedSkusCount: 0,
                    StockSeededCount: 0,
                    UnmatchedCount: 0,
                    RetriedOrdersCount: 0,
                    AllocatedOrdersCount: allocatedTotal,
                    ErrorMessage: null,
                    []),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogJobError(logger, ex, job.JobId, job.ChannelId);
            await coreApi.UpdateSyncJobProgressAsync(
                new UpdateSyncJobProgressCommand(
                    job.TenantId,
                    job.JobId,
                    Status: "Failed",
                    pagesProcessed,
                    fetchedTotal,
                    0,
                    0,
                    0,
                    0,
                    0,
                    allocatedTotal,
                    ErrorMessage: ex is ConnectorOperationException ? ex.Message : "Order sync failed due to an unexpected error.",
                    []),
                ct).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error polling for sync jobs")]
    private static partial void LogPollError(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sync job {JobId} for channel {ChannelId} failed")]
    private static partial void LogJobError(ILogger logger, Exception ex, Guid jobId, string channelId);
}
