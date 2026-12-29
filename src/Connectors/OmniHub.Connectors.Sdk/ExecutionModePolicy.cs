using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Sdk;

/// <summary>
/// Sanitized audit record emitted whenever an outbound write is intercepted in <see cref="TenantExecutionMode.Shadow"/>.
/// Must never include credentials, tokens, or PII.
/// </summary>
public sealed record ShadowInterceptRecord(
    TenantId TenantId,
    string Provider,
    string Operation,
    string TargetId,
    string Summary);

/// <summary>
/// Enforces <see cref="TenantExecutionMode"/> uniformly across all <see cref="IListingPublisher"/> connectors
/// so individual connectors never branch on shadow mode (APOSD Ch. 5 &amp; 8).
/// </summary>
public sealed class ExecutionModeListingPublisher(
    IListingPublisher inner,
    ITenantExecutionModeResolver modeResolver,
    Action<ShadowInterceptRecord>? onIntercept = null) : IListingPublisher
{
    public string ChannelId => inner.ChannelId;

    public async Task<ListingSyncOutcome> PushStockAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        long availableQty,
        CancellationToken ct = default)
    {
        if (await modeResolver.GetExecutionModeAsync(tenantId, ct).ConfigureAwait(false) != TenantExecutionMode.Live)
        {
            var summary = $"Would push stock={availableQty} to {inner.ChannelId} listing '{externalListingId}'";
            onIntercept?.Invoke(new ShadowInterceptRecord(tenantId, inner.ChannelId, "PushStock", externalListingId, summary));
            return new ListingSyncOutcome.ShadowIntercepted("PushStock", summary);
        }

        return await inner.PushStockAsync(tenantId, channelAccountId, externalListingId, availableQty, ct).ConfigureAwait(false);
    }

    public async Task<ListingSyncOutcome> PushPriceAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        decimal price,
        string currency,
        CancellationToken ct = default)
    {
        if (await modeResolver.GetExecutionModeAsync(tenantId, ct).ConfigureAwait(false) != TenantExecutionMode.Live)
        {
            var summary = $"Would push price={price} {currency} to {inner.ChannelId} listing '{externalListingId}'";
            onIntercept?.Invoke(new ShadowInterceptRecord(tenantId, inner.ChannelId, "PushPrice", externalListingId, summary));
            return new ListingSyncOutcome.ShadowIntercepted("PushPrice", summary);
        }

        return await inner.PushPriceAsync(tenantId, channelAccountId, externalListingId, price, currency, ct).ConfigureAwait(false);
    }

    public async Task<ListingSyncOutcome> PushTrackingAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalOrderId,
        string carrierCode,
        string trackingNumber,
        CancellationToken ct = default)
    {
        if (await modeResolver.GetExecutionModeAsync(tenantId, ct).ConfigureAwait(false) != TenantExecutionMode.Live)
        {
            var summary = $"Would push tracking={trackingNumber} ({carrierCode}) to {inner.ChannelId} order '{externalOrderId}'";
            onIntercept?.Invoke(new ShadowInterceptRecord(tenantId, inner.ChannelId, "PushTracking", externalOrderId, summary));
            return new ListingSyncOutcome.ShadowIntercepted("PushTracking", summary);
        }

        return await inner.PushTrackingAsync(tenantId, channelAccountId, externalOrderId, carrierCode, trackingNumber, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Enforces <see cref="TenantExecutionMode"/> uniformly across all <see cref="ICarrierGateway"/> connectors,
/// guaranteeing zero billable courier API calls while a tenant is in <see cref="TenantExecutionMode.Shadow"/>.
/// </summary>
public sealed class ExecutionModeCarrierGateway(
    ICarrierGateway inner,
    ITenantExecutionModeResolver modeResolver,
    Action<ShadowInterceptRecord>? onIntercept = null) : ICarrierGateway
{
    public string CarrierCode => inner.CarrierCode;

    public async Task<LabelCreationOutcome> CreateLabelAsync(
        CanonicalShipmentRequest request,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (await modeResolver.GetExecutionModeAsync(request.TenantId, ct).ConfigureAwait(false) != TenantExecutionMode.Live)
        {
            var simulatedTracking = $"SHADOW-{inner.CarrierCode.ToUpperInvariant()}-{request.OrderId:N}"[..Math.Min(32, 8 + inner.CarrierCode.Length + 32)];
            var summary = $"Simulated label for order '{request.OrderId}' via {inner.CarrierCode} (no carrier call made)";
            onIntercept?.Invoke(new ShadowInterceptRecord(request.TenantId, inner.CarrierCode, "CreateLabel", request.OrderId.ToString("D"), summary));
            return new LabelCreationOutcome.ShadowSimulated(simulatedTracking, LabelFormat.Pdf, summary);
        }

        return await inner.CreateLabelAsync(request, idempotencyKey, ct).ConfigureAwait(false);
    }

    public async Task<LabelReconciliationOutcome> ReconcileLabelAsync(
        TenantId tenantId,
        string channelAccountId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (await modeResolver.GetExecutionModeAsync(tenantId, ct).ConfigureAwait(false) != TenantExecutionMode.Live)
        {
            return new LabelReconciliationOutcome.ConfirmedNotCreated();
        }

        return await inner.ReconcileLabelAsync(tenantId, channelAccountId, idempotencyKey, ct).ConfigureAwait(false);
    }

    public async Task<LabelCancellationOutcome> CancelLabelAsync(
        TenantId tenantId,
        string channelAccountId,
        string trackingNumber,
        CancellationToken ct = default)
    {
        if (await modeResolver.GetExecutionModeAsync(tenantId, ct).ConfigureAwait(false) != TenantExecutionMode.Live)
        {
            var summary = $"Simulated cancellation of tracking '{trackingNumber}' via {inner.CarrierCode} (no carrier call made)";
            onIntercept?.Invoke(new ShadowInterceptRecord(tenantId, inner.CarrierCode, "CancelLabel", trackingNumber, summary));
            return new LabelCancellationOutcome.ShadowSimulated(trackingNumber, summary);
        }

        return await inner.CancelLabelAsync(tenantId, channelAccountId, trackingNumber, ct).ConfigureAwait(false);
    }
}
