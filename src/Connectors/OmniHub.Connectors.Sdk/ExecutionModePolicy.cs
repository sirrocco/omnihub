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
            var summary = DiagnosticSanitizer.SanitizeDiagnosticText(
                $"Would push stock={availableQty} to {inner.ChannelId} listing '{externalListingId}'", 300);
            onIntercept?.Invoke(new ShadowInterceptRecord(tenantId, inner.ChannelId, "PushStock", externalListingId, summary));
            var intercepted = new ListingSyncOutcome.ShadowIntercepted("PushStock", summary);
            ConnectorTelemetry.RecordListingOutcome(inner.ChannelId, "PushStock", intercepted);
            return intercepted;
        }

        var outcome = await inner.PushStockAsync(tenantId, channelAccountId, externalListingId, availableQty, ct).ConfigureAwait(false);
        ConnectorTelemetry.RecordListingOutcome(inner.ChannelId, "PushStock", outcome);
        return outcome;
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
            var summary = DiagnosticSanitizer.SanitizeDiagnosticText(
                $"Would push price={price} {currency} to {inner.ChannelId} listing '{externalListingId}'", 300);
            onIntercept?.Invoke(new ShadowInterceptRecord(tenantId, inner.ChannelId, "PushPrice", externalListingId, summary));
            var intercepted = new ListingSyncOutcome.ShadowIntercepted("PushPrice", summary);
            ConnectorTelemetry.RecordListingOutcome(inner.ChannelId, "PushPrice", intercepted);
            return intercepted;
        }

        var outcome = await inner.PushPriceAsync(tenantId, channelAccountId, externalListingId, price, currency, ct).ConfigureAwait(false);
        ConnectorTelemetry.RecordListingOutcome(inner.ChannelId, "PushPrice", outcome);
        return outcome;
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
            var summary = DiagnosticSanitizer.SanitizeDiagnosticText(
                $"Would push tracking={trackingNumber} ({carrierCode}) to {inner.ChannelId} order '{externalOrderId}'", 300);
            onIntercept?.Invoke(new ShadowInterceptRecord(tenantId, inner.ChannelId, "PushTracking", externalOrderId, summary));
            var intercepted = new ListingSyncOutcome.ShadowIntercepted("PushTracking", summary);
            ConnectorTelemetry.RecordListingOutcome(inner.ChannelId, "PushTracking", intercepted);
            return intercepted;
        }

        var outcome = await inner.PushTrackingAsync(tenantId, channelAccountId, externalOrderId, carrierCode, trackingNumber, ct).ConfigureAwait(false);
        ConnectorTelemetry.RecordListingOutcome(inner.ChannelId, "PushTracking", outcome);
        return outcome;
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
            var summary = DiagnosticSanitizer.SanitizeDiagnosticText(
                $"Simulated label for order '{request.OrderId}' via {inner.CarrierCode} (no carrier call made)", 300);
            onIntercept?.Invoke(new ShadowInterceptRecord(request.TenantId, inner.CarrierCode, "CreateLabel", request.OrderId.ToString("D"), summary));
            var simulated = new LabelCreationOutcome.ShadowSimulated(simulatedTracking, LabelFormat.Pdf, summary);
            ConnectorTelemetry.RecordLabelOutcome(inner.CarrierCode, "CreateLabel", simulated);
            return simulated;
        }

        var outcome = await inner.CreateLabelAsync(request, idempotencyKey, ct).ConfigureAwait(false);
        ConnectorTelemetry.RecordLabelOutcome(inner.CarrierCode, "CreateLabel", outcome);
        return outcome;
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
            var summary = DiagnosticSanitizer.SanitizeDiagnosticText(
                $"Simulated cancellation of tracking '{trackingNumber}' via {inner.CarrierCode} (no carrier call made)", 300);
            onIntercept?.Invoke(new ShadowInterceptRecord(tenantId, inner.CarrierCode, "CancelLabel", trackingNumber, summary));
            var simulated = new LabelCancellationOutcome.ShadowSimulated(trackingNumber, summary);
            ConnectorTelemetry.RecordCancelOutcome(inner.CarrierCode, simulated);
            return simulated;
        }

        var outcome = await inner.CancelLabelAsync(tenantId, channelAccountId, trackingNumber, ct).ConfigureAwait(false);
        ConnectorTelemetry.RecordCancelOutcome(inner.CarrierCode, outcome);
        return outcome;
    }
}
