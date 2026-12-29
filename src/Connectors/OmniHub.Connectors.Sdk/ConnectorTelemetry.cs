using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace OmniHub.Connectors.Sdk;

/// <summary>
/// Standardized OpenTelemetry metrics and trace source for all external connectors.
/// Tracks canonical outcomes and upstream API deprecation headers without ever recording secrets or PII.
/// </summary>
public static class ConnectorTelemetry
{
    public const string MeterName = "OmniHub.Connectors";
    public const string ActivitySourceName = "OmniHub.Connectors";

    private static readonly Meter Meter = new(MeterName, "1.0.0");
    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, "1.0.0");

    private static readonly Counter<long> OutcomeCounter = Meter.CreateCounter<long>(
        name: "omnihub.connector.outcomes",
        unit: "{call}",
        description: "Count of outbound connector calls grouped by channel, operation, and canonical outcome.");

    private static readonly Counter<long> DeprecationCounter = Meter.CreateCounter<long>(
        name: "omnihub.connector.deprecation_warnings",
        unit: "{warning}",
        description: "Count of upstream HTTP responses containing API deprecation or sunset headers.");

    private static readonly string[] DeprecationHeaderNames =
    [
        "Deprecation",
        "Sunset",
        "X-Shopify-API-Deprecated-Reason",
    ];

    public static void RecordListingOutcome(string channelId, string operation, ListingSyncOutcome outcome)
    {
        var label = outcome switch
        {
            ListingSyncOutcome.Updated => "updated",
            ListingSyncOutcome.AlreadyEnded => "already_ended",
            ListingSyncOutcome.ShadowIntercepted => "shadow_intercepted",
            ListingSyncOutcome.RetryableFailure => "retryable_failure",
            ListingSyncOutcome.RejectedPermanent => "rejected_permanent",
            _ => "unknown",
        };

        OutcomeCounter.Add(1,
            new KeyValuePair<string, object?>("channel", channelId),
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("outcome", label));
    }

    public static void RecordLabelOutcome(string carrierCode, string operation, LabelCreationOutcome outcome)
    {
        var label = outcome switch
        {
            LabelCreationOutcome.Created => "created",
            LabelCreationOutcome.ShadowSimulated => "shadow_simulated",
            LabelCreationOutcome.RejectedPermanent => "rejected_permanent",
            LabelCreationOutcome.RetryableFailure => "retryable_failure",
            LabelCreationOutcome.UncertainTimeout => "uncertain_timeout",
            _ => "unknown",
        };

        OutcomeCounter.Add(1,
            new KeyValuePair<string, object?>("channel", carrierCode),
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("outcome", label));
    }

    public static void RecordCancelOutcome(string carrierCode, LabelCancellationOutcome outcome)
    {
        var label = outcome switch
        {
            LabelCancellationOutcome.Cancelled => "cancelled",
            LabelCancellationOutcome.ShadowSimulated => "shadow_simulated",
            LabelCancellationOutcome.AlreadyPickedUp => "already_picked_up",
            LabelCancellationOutcome.NotFound => "not_found",
            LabelCancellationOutcome.RejectedPermanent => "rejected_permanent",
            LabelCancellationOutcome.RetryableFailure => "retryable_failure",
            _ => "unknown",
        };

        OutcomeCounter.Add(1,
            new KeyValuePair<string, object?>("channel", carrierCode),
            new KeyValuePair<string, object?>("operation", "CancelLabel"),
            new KeyValuePair<string, object?>("outcome", label));
    }

    /// <summary>
    /// Inspects an upstream HTTP response for standard/vendor API deprecation headers and emits
    /// a sanitized metric counter (never logging tokens, URLs with query secrets, or PII).
    /// </summary>
    public static int ObserveDeprecationHeaders(HttpResponseMessage response, string channelId)
    {
        ArgumentNullException.ThrowIfNull(response);

        var detected = 0;
        foreach (var headerName in DeprecationHeaderNames)
        {
            if (response.Headers.TryGetValues(headerName, out var values) &&
                values.Any(v => !string.IsNullOrWhiteSpace(v)))
            {
                detected++;
                DeprecationCounter.Add(1,
                    new KeyValuePair<string, object?>("channel", channelId),
                    new KeyValuePair<string, object?>("header", headerName));
            }
        }

        return detected;
    }
}

/// <summary>
/// Outbound HTTP delegating handler that automatically inspects every upstream vendor response
/// for API deprecation and sunset headers without per-adapter boilerplate (APOSD Ch. 8).
/// </summary>
public sealed class DeprecationHeaderTelemetryHandler(string channelId) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        ConnectorTelemetry.ObserveDeprecationHeaders(response, channelId);
        return response;
    }
}
