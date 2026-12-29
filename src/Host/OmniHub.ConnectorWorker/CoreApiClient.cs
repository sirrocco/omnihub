using System.Net;
using System.Net.Http.Json;
using OmniHub.Catalog.Contracts;
using OmniHub.Connectors.Sdk;
using OmniHub.Integrations.Contracts;
using OmniHub.Inventory.Contracts;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Shipping.Contracts;

namespace OmniHub.ConnectorWorker;

internal sealed class CoreApiClient(HttpClient httpClient)
    : IChannelAccountConfigResolver, ITenantExecutionModeResolver
{
    public async ValueTask<ChannelAccountConfig> GetRequiredConfigAsync(
        TenantId tenantId,
        string channelId,
        string channelAccountId,
        CancellationToken ct = default)
    {
        var url = $"/internal/worker/accounts/{tenantId.Value:D}/{Uri.EscapeDataString(channelId)}/{Uri.EscapeDataString(channelAccountId)}";
        var dto = await httpClient.GetFromJsonAsync<ResolvedChannelAccountDto>(url, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Account config for '{channelId}/{channelAccountId}' could not be resolved.");

        return new ChannelAccountConfig(
            dto.TenantId,
            dto.ChannelId,
            dto.AccountId,
            new Uri(dto.BaseUrl, UriKind.Absolute),
            dto.AccessToken,
            dto.WebhookSecret,
            dto.Settings.Count > 0 ? dto.Settings : null,
            dto.Secrets.Count > 0 ? dto.Secrets : null);
    }

    public async ValueTask<TenantExecutionMode> GetExecutionModeAsync(TenantId tenantId, CancellationToken ct = default)
    {
        try
        {
            var resp = await httpClient
                .GetFromJsonAsync<ExecutionModeResponse>($"/internal/worker/tenants/{tenantId.Value:D}/execution-mode", ct)
                .ConfigureAwait(false);

            return string.Equals(resp?.ExecutionMode, nameof(TenantExecutionMode.Live), StringComparison.OrdinalIgnoreCase)
                ? TenantExecutionMode.Live
                : TenantExecutionMode.Shadow;
        }
        catch
        {
            // Fail closed to Shadow on any control-plane/network error.
            return TenantExecutionMode.Shadow;
        }
    }

    public async Task<ClaimedSyncJobDto?> ClaimNextPendingJobAsync(string cellId, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync("/internal/worker/sync-jobs/claim", new { CellId = cellId }, ct)
            .ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<ClaimedSyncJobDto>(ct).ConfigureAwait(false);
    }

    public async Task UpdateSyncJobProgressAsync(UpdateSyncJobProgressCommand cmd, CancellationToken ct)
    {
        var url = $"/internal/worker/sync-jobs/{cmd.TenantId.Value:D}/{cmd.JobId:D}/progress";
        using var resp = await httpClient.PutAsJsonAsync(url, cmd, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<ChannelListingImportResult> ImportChannelListingsAsync(ImportChannelListingsCommand cmd, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync("/internal/worker/catalog/import-listings", cmd, ct)
            .ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<ChannelListingImportResult>(ct).ConfigureAwait(false))!;
    }

    public async Task<IReadOnlyList<ChannelListingDto>> GetListingsForSkuAsync(TenantId tenantId, Guid skuId, CancellationToken ct)
    {
        var url = $"/internal/worker/catalog/listings-for-sku/{tenantId.Value:D}/{skuId:D}";
        return await httpClient.GetFromJsonAsync<ChannelListingDto[]>(url, ct).ConfigureAwait(false) ?? [];
    }

    public async Task<bool> SeedInitialStockAsync(
        TenantId tenantId,
        Guid warehouseId,
        Guid binId,
        Guid skuId,
        long quantity,
        decimal unitCost,
        string currency,
        string idempotencyKey,
        CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            "/internal/worker/inventory/seed-stock",
            new
            {
                TenantId = tenantId,
                WarehouseId = warehouseId,
                BinId = binId,
                SkuId = skuId,
                Quantity = quantity,
                UnitCost = unitCost,
                Currency = currency,
                IdempotencyKey = idempotencyKey,
            },
            ct).ConfigureAwait(false);

        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<SeedStockResponse>(ct).ConfigureAwait(false);
        return body?.Seeded ?? false;
    }

    public async Task<IngestOrderResult> IngestOrderAsync(IngestOrderCommand cmd, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync("/internal/worker/orders/ingest", cmd, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<IngestOrderResult>(ct).ConfigureAwait(false))!;
    }

    public async Task<SyncExternalOrderLifecycleResult> SyncOrderLifecycleAsync(SyncExternalOrderLifecycleCommand cmd, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync("/internal/worker/orders/lifecycle", cmd, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<SyncExternalOrderLifecycleResult>(ct).ConfigureAwait(false))!;
    }

    public async Task<(int Retried, int Allocated)> RetryChannelOrdersAsync(
        TenantId tenantId,
        string channelId,
        bool includeUnmapped,
        bool includeBackordered,
        CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            "/internal/worker/orders/retry-unmapped",
            new
            {
                TenantId = tenantId,
                ChannelId = channelId,
                IncludeUnmapped = includeUnmapped,
                IncludeBackordered = includeBackordered,
            },
            ct).ConfigureAwait(false);

        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<RetryOrdersResponse>(ct).ConfigureAwait(false);
        return (body?.RetriedOrdersCount ?? 0, body?.AllocatedOrdersCount ?? 0);
    }

    public async Task<IReadOnlyList<OutboxEventRecord>> FetchUnpublishedOutboxAsync(string cellId, int batchSize, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            "/internal/worker/outbox/fetch",
            new { CellId = cellId, BatchSize = batchSize },
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<OutboxEventRecord[]>(ct).ConfigureAwait(false) ?? [];
    }

    public async Task AckOutboxAsync(string cellId, IReadOnlyList<long> seqIds, CancellationToken ct)
    {
        if (seqIds.Count == 0)
        {
            return;
        }

        using var resp = await httpClient.PostAsJsonAsync(
            "/internal/worker/outbox/ack",
            new { CellId = cellId, SeqIds = seqIds },
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<ClaimedShipmentDto?> ClaimNextPendingShipmentAsync(string cellId, CancellationToken ct) =>
        await PostClaimAsync("/internal/worker/shipments/claim", cellId, ct).ConfigureAwait(false);

    public async Task<ClaimedShipmentDto?> ClaimNextReconciliationShipmentAsync(string cellId, CancellationToken ct) =>
        await PostClaimAsync("/internal/worker/shipments/claim-reconcile", cellId, ct).ConfigureAwait(false);

    public async Task<ClaimedShipmentDto?> ClaimNextCancellationShipmentAsync(string cellId, CancellationToken ct) =>
        await PostClaimAsync("/internal/worker/shipments/claim-cancel", cellId, ct).ConfigureAwait(false);

    private async Task<ClaimedShipmentDto?> PostClaimAsync(string path, string cellId, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(path, new { CellId = cellId }, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NoContent)
        {
            return null;
        }

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<ClaimedShipmentDto>(ct).ConfigureAwait(false);
    }

    public async Task CompleteShipmentAsync(
        TenantId tenantId,
        Guid shipmentId,
        string trackingNumber,
        string carrierRef,
        string labelFormat,
        byte[]? labelBytes,
        bool channelNotified,
        bool isShadowSimulated,
        CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            $"/internal/worker/shipments/{tenantId.Value:D}/{shipmentId:D}/complete",
            new
            {
                TrackingNumber = trackingNumber,
                CarrierRef = carrierRef,
                LabelFormat = labelFormat,
                LabelPayloadBase64 = labelBytes is { Length: > 0 } ? Convert.ToBase64String(labelBytes) : null,
                ChannelNotified = channelNotified,
                IsShadowSimulated = isShadowSimulated,
            },
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task MarkShipmentReconcilingAsync(TenantId tenantId, Guid shipmentId, string reason, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            $"/internal/worker/shipments/{tenantId.Value:D}/{shipmentId:D}/reconciling",
            new { Reason = reason },
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task MarkShipmentRetryAsync(TenantId tenantId, Guid shipmentId, TimeSpan? retryAfter, string reason, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            $"/internal/worker/shipments/{tenantId.Value:D}/{shipmentId:D}/retry",
            new { RetryAfterSeconds = retryAfter.HasValue ? (int)Math.Ceiling(retryAfter.Value.TotalSeconds) : (int?)null, Reason = reason },
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task MarkShipmentFailedAsync(TenantId tenantId, Guid shipmentId, string reason, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            $"/internal/worker/shipments/{tenantId.Value:D}/{shipmentId:D}/fail",
            new { Reason = reason },
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task CompleteShipmentCancellationAsync(TenantId tenantId, Guid shipmentId, bool cancelled, string? safeErrorMessage, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            $"/internal/worker/shipments/{tenantId.Value:D}/{shipmentId:D}/cancel-complete",
            new { Cancelled = cancelled, SafeErrorMessage = safeErrorMessage },
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<ExternalStockReconcileResult> ReconcileExternalStockAsync(
        TenantId tenantId,
        Guid warehouseId,
        string channelId,
        string channelAccountId,
        string externalListingId,
        long availableQty,
        string idempotencyKey,
        CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            "/internal/worker/inventory/reconcile-external-stock",
            new
            {
                TenantId = tenantId,
                WarehouseId = warehouseId,
                ChannelId = channelId,
                ChannelAccountId = channelAccountId,
                ExternalListingId = externalListingId,
                AvailableQty = availableQty,
                IdempotencyKey = idempotencyKey,
            },
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<ExternalStockReconcileResult>(ct).ConfigureAwait(false)
            ?? new ExternalStockReconcileResult(false, false, 0, 0);
    }

    public sealed record ExternalStockReconcileResult(bool Found, bool Changed, long OnHandDelta, int AllocatedOrdersCount);

    private sealed record ExecutionModeResponse(string ExecutionMode);

    private sealed record SeedStockResponse(bool Seeded);

    private sealed record RetryOrdersResponse(int RetriedOrdersCount, int AllocatedOrdersCount);
}
