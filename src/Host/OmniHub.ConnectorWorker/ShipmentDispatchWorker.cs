using System.Text.Json;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;
using OmniHub.Shipping.Contracts;

namespace OmniHub.ConnectorWorker;

/// <summary>
/// Stateless shipping worker handling billable label creation (zero-retry SideEffect),
/// UncertainTimeout reconciliation (retried Read), AWB cancellation, and automatic
/// tracking push-back to sales channels (Shadow-Mode gated).
/// </summary>
internal sealed partial class ShipmentDispatchWorker(
    IServiceScopeFactory scopeFactory,
    CoreApiClient coreApi,
    IConfiguration configuration,
    ILogger<ShipmentDispatchWorker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cellId = configuration["Worker:CellId"] ?? "shared-1";
        var pollDelay = TimeSpan.FromSeconds(configuration.GetValue("Worker:ShipmentPollSeconds", 2));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var didWork = false;

                var pending = await coreApi.ClaimNextPendingShipmentAsync(cellId, stoppingToken).ConfigureAwait(false);
                if (pending is not null)
                {
                    didWork = true;
                    await ProcessCreateAsync(pending, stoppingToken).ConfigureAwait(false);
                }

                var reconcile = await coreApi.ClaimNextReconciliationShipmentAsync(cellId, stoppingToken).ConfigureAwait(false);
                if (reconcile is not null)
                {
                    didWork = true;
                    await ProcessReconcileAsync(reconcile, stoppingToken).ConfigureAwait(false);
                }

                var cancel = await coreApi.ClaimNextCancellationShipmentAsync(cellId, stoppingToken).ConfigureAwait(false);
                if (cancel is not null)
                {
                    didWork = true;
                    await ProcessCancelAsync(cancel, stoppingToken).ConfigureAwait(false);
                }

                if (!didWork)
                {
                    await Task.Delay(pollDelay, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogWorkerError(logger, ex);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ProcessCreateAsync(ClaimedShipmentDto shipment, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var gateway = ResolveWrappedCarrier(scope.ServiceProvider, shipment.CarrierCode);
        if (gateway is null)
        {
            await coreApi.MarkShipmentFailedAsync(
                shipment.TenantId,
                shipment.ShipmentId,
                $"Carrier '{shipment.CarrierCode}' is not registered in ConnectorWorker.",
                ct).ConfigureAwait(false);
            return;
        }

        var request = ToCanonicalRequest(shipment);
        var outcome = await gateway.CreateLabelAsync(request, shipment.IdempotencyKey, ct).ConfigureAwait(false);

        switch (outcome)
        {
            case LabelCreationOutcome.Created created:
                var channelNotified = created.ChannelAlreadyNotified;
                if (!channelNotified)
                {
                    channelNotified = await TryPushTrackingToChannelAsync(
                        scope.ServiceProvider,
                        shipment,
                        created.TrackingNumber,
                        ct).ConfigureAwait(false);
                }

                await coreApi.CompleteShipmentAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    created.TrackingNumber,
                    created.CarrierRef,
                    created.Format.ToString().ToUpperInvariant(),
                    created.LabelPayload,
                    channelNotified,
                    isShadowSimulated: false,
                    ct).ConfigureAwait(false);
                break;

            case LabelCreationOutcome.ShadowSimulated shadow:
                var shadowPdf = BuildShadowPlaceholderLabel(shipment, shadow.TrackingNumber, shadow.Summary);
                await coreApi.CompleteShipmentAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    shadow.TrackingNumber,
                    "SHADOW-SIMULATED",
                    shadow.Format.ToString().ToUpperInvariant(),
                    shadowPdf,
                    channelNotified: false,
                    isShadowSimulated: true,
                    ct).ConfigureAwait(false);
                break;

            case LabelCreationOutcome.UncertainTimeout timeout:
                await coreApi.MarkShipmentReconcilingAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    timeout.DiagnosticReason,
                    ct).ConfigureAwait(false);
                break;

            case LabelCreationOutcome.RetryableFailure retryable:
                await coreApi.MarkShipmentRetryAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    retryable.RetryAfter,
                    retryable.Reason,
                    ct).ConfigureAwait(false);
                break;

            case LabelCreationOutcome.RejectedPermanent rejected:
                await coreApi.MarkShipmentFailedAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    rejected.SafeMessage,
                    ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task ProcessReconcileAsync(ClaimedShipmentDto shipment, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var gateway = ResolveWrappedCarrier(scope.ServiceProvider, shipment.CarrierCode);
        if (gateway is null)
        {
            await coreApi.MarkShipmentFailedAsync(
                shipment.TenantId,
                shipment.ShipmentId,
                $"Carrier '{shipment.CarrierCode}' is not registered for reconciliation.",
                ct).ConfigureAwait(false);
            return;
        }

        var outcome = await gateway.ReconcileLabelAsync(
            shipment.TenantId,
            shipment.ChannelAccountId,
            shipment.IdempotencyKey,
            ct).ConfigureAwait(false);

        switch (outcome)
        {
            case LabelReconciliationOutcome.Found found:
                var channelNotified = found.Label.ChannelAlreadyNotified;
                if (!channelNotified)
                {
                    channelNotified = await TryPushTrackingToChannelAsync(
                        scope.ServiceProvider,
                        shipment,
                        found.Label.TrackingNumber,
                        ct).ConfigureAwait(false);
                }

                await coreApi.CompleteShipmentAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    found.Label.TrackingNumber,
                    found.Label.CarrierRef,
                    found.Label.Format.ToString().ToUpperInvariant(),
                    found.Label.LabelPayload,
                    channelNotified,
                    isShadowSimulated: false,
                    ct).ConfigureAwait(false);
                break;

            case LabelReconciliationOutcome.ConfirmedNotCreated:
                await coreApi.MarkShipmentFailedAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    "Carrier confirmed no label was created after timeout. Safe to create a fresh shipment.",
                    ct).ConfigureAwait(false);
                break;

            case LabelReconciliationOutcome.RetryableFailure retryable:
                await coreApi.MarkShipmentReconcilingAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    retryable.Reason,
                    ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task ProcessCancelAsync(ClaimedShipmentDto shipment, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shipment.TrackingNumber))
        {
            await coreApi.CompleteShipmentCancellationAsync(
                shipment.TenantId,
                shipment.ShipmentId,
                cancelled: true,
                safeErrorMessage: null,
                ct).ConfigureAwait(false);
            return;
        }

        using var scope = scopeFactory.CreateScope();
        var gateway = ResolveWrappedCarrier(scope.ServiceProvider, shipment.CarrierCode);
        if (gateway is null)
        {
            await coreApi.CompleteShipmentCancellationAsync(
                shipment.TenantId,
                shipment.ShipmentId,
                cancelled: false,
                safeErrorMessage: $"Carrier '{shipment.CarrierCode}' is not registered.",
                ct).ConfigureAwait(false);
            return;
        }

        var outcome = await gateway.CancelLabelAsync(
            shipment.TenantId,
            shipment.ChannelAccountId,
            shipment.TrackingNumber,
            ct).ConfigureAwait(false);

        switch (outcome)
        {
            case LabelCancellationOutcome.Cancelled:
            case LabelCancellationOutcome.ShadowSimulated:
            case LabelCancellationOutcome.NotFound:
                await coreApi.CompleteShipmentCancellationAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    cancelled: true,
                    safeErrorMessage: null,
                    ct).ConfigureAwait(false);
                break;

            case LabelCancellationOutcome.AlreadyPickedUp pickedUp:
                await coreApi.CompleteShipmentCancellationAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    cancelled: false,
                    safeErrorMessage: pickedUp.SafeMessage,
                    ct).ConfigureAwait(false);
                break;

            case LabelCancellationOutcome.RejectedPermanent rejected:
                await coreApi.CompleteShipmentCancellationAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    cancelled: false,
                    safeErrorMessage: rejected.SafeMessage,
                    ct).ConfigureAwait(false);
                break;

            case LabelCancellationOutcome.RetryableFailure retryable:
                await coreApi.CompleteShipmentCancellationAsync(
                    shipment.TenantId,
                    shipment.ShipmentId,
                    cancelled: false,
                    safeErrorMessage: $"Temporary carrier error during cancellation: {retryable.Reason}",
                    ct).ConfigureAwait(false);
                break;
        }
    }

    private ExecutionModeCarrierGateway? ResolveWrappedCarrier(IServiceProvider sp, string carrierCode)
    {
        var raw = sp.GetRequiredService<IEnumerable<ICarrierGateway>>()
            .FirstOrDefault(g => string.Equals(g.CarrierCode, carrierCode, StringComparison.OrdinalIgnoreCase));

        if (raw is null)
        {
            return null;
        }

        var modeResolver = sp.GetRequiredService<ITenantExecutionModeResolver>();
        return new ExecutionModeCarrierGateway(
            raw,
            modeResolver,
            intercept => LogShadowIntercept(logger, intercept.TenantId, intercept.Provider, intercept.Operation, intercept.TargetId));
    }

    private async Task<bool> TryPushTrackingToChannelAsync(
        IServiceProvider sp,
        ClaimedShipmentDto shipment,
        string trackingNumber,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shipment.ChannelId) || string.IsNullOrWhiteSpace(shipment.ExternalOrderId))
        {
            return false;
        }

        var rawPublisher = sp.GetRequiredService<IEnumerable<IListingPublisher>>()
            .FirstOrDefault(p => string.Equals(p.ChannelId, shipment.ChannelId, StringComparison.OrdinalIgnoreCase));

        if (rawPublisher is null)
        {
            return false;
        }

        var modeResolver = sp.GetRequiredService<ITenantExecutionModeResolver>();
        var publisher = new ExecutionModeListingPublisher(
            rawPublisher,
            modeResolver,
            intercept => LogShadowIntercept(logger, intercept.TenantId, intercept.Provider, intercept.Operation, intercept.TargetId));

        var outcome = await publisher.PushTrackingAsync(
            shipment.TenantId,
            shipment.OrderChannelAccountId ?? "default",
            shipment.ExternalOrderId,
            shipment.CarrierCode,
            trackingNumber,
            ct).ConfigureAwait(false);

        return outcome is ListingSyncOutcome.Updated;
    }

    private static CanonicalShipmentRequest ToCanonicalRequest(ClaimedShipmentDto s)
    {
        var format = string.Equals(s.LabelFormat, "ZPL", StringComparison.OrdinalIgnoreCase)
            ? LabelFormat.Zpl
            : LabelFormat.Pdf;

        CanonicalSenderOverride? senderOverride = null;
        if (!string.IsNullOrWhiteSpace(s.SenderOverrideJson))
        {
            senderOverride = JsonSerializer.Deserialize<CanonicalSenderOverride>(s.SenderOverrideJson, JsonOptions);
        }

        return new CanonicalShipmentRequest(
            s.TenantId,
            s.ChannelAccountId,
            s.OrderId,
            s.RecipientName,
            s.RecipientStreet,
            s.RecipientPostalCode,
            s.RecipientCity,
            s.RecipientCountry,
            s.WeightKg,
            s.ChannelId,
            s.ExternalOrderId,
            s.RecipientCounty,
            s.RecipientPhone,
            s.RecipientEmail,
            s.ServiceCode,
            format,
            s.LabelPaperSize,
            s.CashOnDeliveryAmount,
            s.Currency,
            s.PickupPointId,
            s.ParcelCount,
            s.LengthCm,
            s.WidthCm,
            s.HeightCm,
            s.Contents,
            s.Notes,
            senderOverride);
    }

    private static byte[] BuildShadowPlaceholderLabel(ClaimedShipmentDto shipment, string trackingNumber, string summary)
    {
        // Minimal valid PDF document containing Shadow Mode metadata so operators can preview/test download safely.
        var text = $"SHADOW MODE LABEL | {shipment.CarrierCode.ToUpperInvariant()} | AWB: {trackingNumber} | {summary}";
        var escaped = text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
        var stream = $"BT /F1 11 Tf 36 740 Td ({escaped}) Tj ET";
        var pdf = $"%PDF-1.4\n1 0 obj<< /Type /Catalog /Pages 2 0 R >>endobj\n" +
                  $"2 0 obj<< /Type /Pages /Kids [3 0 R] /Count 1 >>endobj\n" +
                  $"3 0 obj<< /Type /Page /Parent 2 0 R /MediaBox [0 0 420 800] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>endobj\n" +
                  $"4 0 obj<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>endobj\n" +
                  $"5 0 obj<< /Length {stream.Length} >>stream\n{stream}\nendstream endobj\n" +
                  $"xref\n0 6\n0000000000 65535 f \ntrailer<< /Size 6 /Root 1 0 R >>\nstartxref\n0\n%%EOF\n";
        return System.Text.Encoding.ASCII.GetBytes(pdf);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "ShipmentDispatchWorker poll iteration failed")]
    private static partial void LogWorkerError(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shadow mode intercepted {Operation} for TenantId={TenantId} Provider={Provider} Target={TargetId}")]
    private static partial void LogShadowIntercept(ILogger logger, TenantId tenantId, string provider, string operation, string targetId);
}
