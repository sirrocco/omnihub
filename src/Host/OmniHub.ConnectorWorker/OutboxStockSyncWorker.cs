using System.Text.Json;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;

namespace OmniHub.ConnectorWorker;

/// <summary>
/// Relays unpublished StockChanged outbox_events through StockSyncCoalescer and
/// ExecutionModeListingPublisher (enforcing Shadow Mode fail-closed across all channels).
/// </summary>
internal sealed partial class OutboxStockSyncWorker(
    IServiceScopeFactory scopeFactory,
    CoreApiClient coreApi,
    StockSyncCoalescer coalescer,
    IConfiguration configuration,
    ILogger<OutboxStockSyncWorker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cellId = configuration["Worker:CellId"] ?? "shared-1";
        var debounceWindow = TimeSpan.FromSeconds(configuration.GetValue("Worker:OutboxDebounceSeconds", 3));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var events = await coreApi.FetchUnpublishedOutboxAsync(cellId, batchSize: 100, stoppingToken).ConfigureAwait(false);
                if (events.Count == 0)
                {
                    await Task.Delay(debounceWindow, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                var processedSeqIds = new List<long>(events.Count);
                var channelsToFlush = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var evt in events)
                {
                    if (!string.Equals(evt.EventType, "StockChanged", StringComparison.Ordinal))
                    {
                        processedSeqIds.Add(evt.SeqId);
                        continue;
                    }

                    var payload = JsonSerializer.Deserialize<StockChangedPayload>(evt.PayloadJson, JsonOptions);
                    if (payload is null)
                    {
                        processedSeqIds.Add(evt.SeqId);
                        continue;
                    }

                    var listings = await coreApi.GetListingsForSkuAsync(evt.TenantId, payload.SkuId, stoppingToken).ConfigureAwait(false);
                    foreach (var listing in listings)
                    {
                        // Echo-loop guard (BaseLinker StockSyncMode): only push stock to PushToChannel accounts.
                        try
                        {
                            var accountCfg = await coreApi.GetRequiredConfigAsync(
                                evt.TenantId, listing.ChannelId, listing.ChannelAccountId, stoppingToken).ConfigureAwait(false);
                            if (accountCfg.GetStockSyncMode() != StockSyncMode.PushToChannel)
                            {
                                continue;
                            }
                        }
                        catch
                        {
                            // Skip accounts without valid config rather than blocking other channels.
                            continue;
                        }

                        var effectiveQty = listing.PackMultiplier > 1
                            ? payload.AvailableQty / listing.PackMultiplier
                            : payload.AvailableQty;

                        coalescer.Enqueue(
                            evt.TenantId,
                            listing.ChannelId,
                            listing.ChannelAccountId,
                            listing.ExternalListingId,
                            Math.Max(0, effectiveQty),
                            payload.Version);

                        channelsToFlush.Add(listing.ChannelId);
                    }

                    processedSeqIds.Add(evt.SeqId);
                }

                if (channelsToFlush.Count > 0)
                {
                    using var scope = scopeFactory.CreateScope();
                    var publishers = scope.ServiceProvider.GetRequiredService<IEnumerable<IListingPublisher>>()
                        .ToDictionary(p => p.ChannelId, StringComparer.OrdinalIgnoreCase);

                    foreach (var channelId in channelsToFlush)
                    {
                        if (!publishers.TryGetValue(channelId, out var rawPublisher))
                        {
                            continue;
                        }

                        // ADR-003 & Secure by Design: ALWAYS wrap outbound publishers in ExecutionModeListingPublisher.
                        var guarded = new ExecutionModeListingPublisher(
                            rawPublisher,
                            coreApi,
                            intercept => LogShadowIntercept(logger, intercept.TenantId, intercept.Provider, intercept.Operation, intercept.TargetId));

                        await coalescer.FlushChannelAsync(channelId, guarded, stoppingToken).ConfigureAwait(false);
                    }
                }

                await coreApi.AckOutboxAsync(cellId, processedSeqIds, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogRelayError(logger, ex);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Shadow mode intercepted outbound {Operation} for TenantId={TenantId} Provider={Provider} Target={TargetId}")]
    private static partial void LogShadowIntercept(
        ILogger logger, TenantId tenantId, string provider, string operation, string targetId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox stock sync relay cycle failed")]
    private static partial void LogRelayError(ILogger logger, Exception ex);

    private sealed record StockChangedPayload(
        Guid TenantId,
        Guid WarehouseId,
        Guid SkuId,
        long OnHandQty,
        long ReservedQty,
        long AvailableQty,
        long Version,
        string MovementType);
}
