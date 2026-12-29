using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using OmniHub.Connectors.FanCourier.Http;
using OmniHub.Connectors.FanCourier.Mapping;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace OmniHub.Connectors.FanCourier;

internal sealed class FanCourierCarrierGateway(
    IHttpClientFactory httpClientFactory,
    IChannelAccountConfigResolver accountResolver,
    FanCourierTokenCache tokenCache,
    FanCourierRateLimiter rateLimiter,
    IOptions<FanCourierOptions> options,
    TimeProvider timeProvider) : ICarrierGateway
{
    public string CarrierCode => FanCourierMapper.CarrierCode;

    public async Task<LabelCreationOutcome> CreateLabelAsync(
        CanonicalShipmentRequest request,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        ChannelAccountConfig account;
        try
        {
            account = await accountResolver.GetRequiredConfigAsync(
                request.TenantId, CarrierCode, request.ChannelAccountId, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return new LabelCreationOutcome.RejectedPermanent(
                CarrierErrorCode.ValidationFailed,
                "FAN Courier account is not configured for this tenant.");
        }

        if (!FanCourierMapper.TryResolveClientId(account, out var clientId))
        {
            return new LabelCreationOutcome.RejectedPermanent(
                CarrierErrorCode.ValidationFailed,
                "FAN Courier account is missing a valid clientId.");
        }

        if (request.CashOnDeliveryAmount > 0m &&
            string.IsNullOrWhiteSpace(request.SenderOverride?.Iban) &&
            string.IsNullOrWhiteSpace(FanCourierMapper.GetSecretOrSetting(account, "iban")))
        {
            return new LabelCreationOutcome.RejectedPermanent(
                CarrierErrorCode.ValidationFailed,
                "Cont Colector (COD) shipments require an IBAN on the FAN Courier account or sender override.");
        }

        var baseUri = ResolveBaseUri(account);

        using var lease = await rateLimiter.AcquireAsync(request.TenantId, request.ChannelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            return new LabelCreationOutcome.RetryableFailure(
                TimeSpan.FromSeconds(2),
                "Per-tenant FAN Courier rate limit exceeded.");
        }

        var token = await tokenCache.GetTokenAsync(account, baseUri, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new LabelCreationOutcome.RejectedPermanent(
                CarrierErrorCode.Unauthorized,
                "Failed to authenticate with FAN Courier API.");
        }

        var payload = FanCourierMapper.ToCreateAwbRequest(request, account, clientId, idempotencyKey);
        var sideEffectClient = httpClientFactory.CreateClient(FanCourierConnectorRegistration.SideEffectClientName);

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/intern-awb"))
            {
                Content = JsonContent.Create(payload, FanCourierJsonContext.Default.FanCourierCreateAwbRequest),
            };
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await sideEffectClient.SendAsync(httpReq, ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                tokenCache.Invalidate(account);
                return new LabelCreationOutcome.RejectedPermanent(
                    CarrierErrorCode.Unauthorized,
                    "FAN Courier rejected the authentication token.");
            }

            if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var retryAfter = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
                return new LabelCreationOutcome.RetryableFailure(retryAfter, $"FAN Courier returned HTTP {(int)resp.StatusCode}.");
            }

            if ((int)resp.StatusCode is >= 400 and < 500)
            {
                return new LabelCreationOutcome.RejectedPermanent(
                    CarrierErrorCode.ValidationFailed,
                    $"FAN Courier rejected shipment validation (HTTP {(int)resp.StatusCode}).");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new LabelCreationOutcome.UncertainTimeout(
                    idempotencyKey,
                    $"FAN Courier returned unexpected HTTP {(int)resp.StatusCode} during AWB creation.");
            }

            var awbResp = await resp.Content.ReadFromJsonAsync(
                FanCourierJsonContext.Default.FanCourierCreateAwbResponse, ct).ConfigureAwait(false);

            var first = awbResp?.Response is { Count: > 0 } items ? items[0] : null;
            if (first is null)
            {
                return new LabelCreationOutcome.UncertainTimeout(
                    idempotencyKey,
                    "FAN Courier returned an empty AWB response payload.");
            }

            if (first.Errors is { Count: > 0 })
            {
                var summary = string.Join("; ", first.Errors.Select(kv => $"{kv.Key}: {string.Join(", ", kv.Value)}"));
                return new LabelCreationOutcome.RejectedPermanent(
                    CarrierErrorCode.ValidationFailed,
                    $"FAN Courier validation error: {summary}");
            }

            if (!first.AwbNumber.HasValue || first.AwbNumber.Value <= 0)
            {
                return new LabelCreationOutcome.UncertainTimeout(
                    idempotencyKey,
                    "FAN Courier did not return an AWB number.");
            }

            var awbStr = first.AwbNumber.Value.ToString(CultureInfo.InvariantCulture);
            var labelBytes = await DownloadLabelBytesAsync(
                baseUri,
                token,
                clientId,
                awbStr,
                request.RequestedLabelFormat,
                request.LabelPaperSize,
                ct).ConfigureAwait(false);

            return new LabelCreationOutcome.Created(
                TrackingNumber: awbStr,
                LabelPayload: labelBytes,
                Format: request.RequestedLabelFormat,
                CarrierRef: awbStr,
                ChannelAlreadyNotified: false);
        }
        catch (BrokenCircuitException)
        {
            return new LabelCreationOutcome.RetryableFailure(
                TimeSpan.FromSeconds(30),
                "FAN Courier circuit breaker is open.");
        }
        catch (TimeoutRejectedException)
        {
            return new LabelCreationOutcome.UncertainTimeout(
                idempotencyKey,
                "FAN Courier AWB creation timed out; reconciling before any re-booking.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new LabelCreationOutcome.UncertainTimeout(
                idempotencyKey,
                "FAN Courier AWB creation timed out; reconciling before any re-booking.");
        }
        catch (HttpRequestException ex)
        {
            return new LabelCreationOutcome.UncertainTimeout(
                idempotencyKey,
                $"Network interruption during FAN Courier AWB creation ({ex.StatusCode?.ToString() ?? "transport"}).");
        }
    }

    public async Task<LabelReconciliationOutcome> ReconcileLabelAsync(
        TenantId tenantId,
        string channelAccountId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ChannelAccountConfig account;
        try
        {
            account = await accountResolver.GetRequiredConfigAsync(tenantId, CarrierCode, channelAccountId, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return new LabelReconciliationOutcome.ConfirmedNotCreated();
        }

        if (!FanCourierMapper.TryResolveClientId(account, out var clientId))
        {
            return new LabelReconciliationOutcome.ConfirmedNotCreated();
        }

        var baseUri = ResolveBaseUri(account);
        var token = await tokenCache.GetTokenAsync(account, baseUri, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new LabelReconciliationOutcome.RetryableFailure(TimeSpan.FromSeconds(10), "Unable to authenticate for reconciliation.");
        }

        var readClient = httpClientFactory.CreateClient(FanCourierConnectorRegistration.ReadClientName);
        var today = timeProvider.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var tag = FanCourierMapper.BuildObservationTag(idempotencyKey);

        try
        {
            var reportUri = new Uri(baseUri, $"/reports/awb?clientId={clientId}&date={today}");
            using var req = new HttpRequestMessage(HttpMethod.Get, reportUri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await readClient.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new LabelReconciliationOutcome.ConfirmedNotCreated();
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new LabelReconciliationOutcome.RetryableFailure(
                    TimeSpan.FromSeconds(10),
                    $"FAN Courier report endpoint returned HTTP {(int)resp.StatusCode}.");
            }

            var report = await resp.Content.ReadFromJsonAsync(
                FanCourierJsonContext.Default.FanCourierReportResponse, ct).ConfigureAwait(false);

            var matched = report?.Data?.FirstOrDefault(r =>
                r.Info?.AwbNumber is > 0 &&
                r.Info.Observation is not null &&
                r.Info.Observation.Contains(tag, StringComparison.Ordinal));

            if (matched?.Info?.AwbNumber is null)
            {
                return new LabelReconciliationOutcome.ConfirmedNotCreated();
            }

            var awbStr = matched.Info.AwbNumber.Value.ToString(CultureInfo.InvariantCulture);
            var labelBytes = await DownloadLabelBytesAsync(
                baseUri, token, clientId, awbStr, LabelFormat.Pdf, "A6", ct).ConfigureAwait(false);

            return new LabelReconciliationOutcome.Found(
                new LabelCreationOutcome.Created(awbStr, labelBytes, LabelFormat.Pdf, awbStr, ChannelAlreadyNotified: false));
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutRejectedException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new LabelReconciliationOutcome.RetryableFailure(TimeSpan.FromSeconds(10), "Transient error querying FAN Courier AWB report.");
        }
    }

    public async Task<LabelCancellationOutcome> CancelLabelAsync(
        TenantId tenantId,
        string channelAccountId,
        string trackingNumber,
        CancellationToken ct = default)
    {
        ChannelAccountConfig account;
        try
        {
            account = await accountResolver.GetRequiredConfigAsync(tenantId, CarrierCode, channelAccountId, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return new LabelCancellationOutcome.RejectedPermanent(
                CarrierErrorCode.ValidationFailed,
                "FAN Courier account is not configured.");
        }

        if (!FanCourierMapper.TryResolveClientId(account, out var clientId))
        {
            return new LabelCancellationOutcome.RejectedPermanent(
                CarrierErrorCode.ValidationFailed,
                "FAN Courier account is missing a valid clientId.");
        }

        var baseUri = ResolveBaseUri(account);
        var token = await tokenCache.GetTokenAsync(account, baseUri, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new LabelCancellationOutcome.RejectedPermanent(
                CarrierErrorCode.Unauthorized,
                "Failed to authenticate with FAN Courier API.");
        }

        var sideEffectClient = httpClientFactory.CreateClient(FanCourierConnectorRegistration.SideEffectClientName);

        try
        {
            var deleteUri = new Uri(baseUri, $"/intern-awb?clientId={clientId}&awb={Uri.EscapeDataString(trackingNumber)}");
            using var req = new HttpRequestMessage(HttpMethod.Delete, deleteUri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await sideEffectClient.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                return new LabelCancellationOutcome.Cancelled(trackingNumber);
            }

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new LabelCancellationOutcome.NotFound();
            }

            if (resp.StatusCode == HttpStatusCode.Conflict)
            {
                return new LabelCancellationOutcome.AlreadyPickedUp(
                    "AWB cannot be cancelled because it has already been scanned or picked up by FAN Courier.");
            }

            if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                return new LabelCancellationOutcome.RetryableFailure(
                    resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5),
                    $"FAN Courier returned HTTP {(int)resp.StatusCode} on cancellation.");
            }

            return new LabelCancellationOutcome.RejectedPermanent(
                CarrierErrorCode.ValidationFailed,
                $"FAN Courier rejected AWB cancellation (HTTP {(int)resp.StatusCode}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutRejectedException or TaskCanceledException or BrokenCircuitException && !ct.IsCancellationRequested)
        {
            return new LabelCancellationOutcome.RetryableFailure(TimeSpan.FromSeconds(10), "Temporary network error cancelling FAN Courier AWB.");
        }
    }

    private async Task<byte[]> DownloadLabelBytesAsync(
        Uri baseUri,
        string token,
        long clientId,
        string awbNumber,
        LabelFormat format,
        string paperSize,
        CancellationToken ct)
    {
        var readClient = httpClientFactory.CreateClient(FanCourierConnectorRegistration.ReadClientName);
        var query = format == LabelFormat.Zpl
            ? $"/awb/label?clientId={clientId}&awbs[]={Uri.EscapeDataString(awbNumber)}&zpl=1"
            : $"/awb/label?clientId={clientId}&awbs[]={Uri.EscapeDataString(awbNumber)}&pdf=1&format={Uri.EscapeDataString(paperSize)}";

        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, query));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await readClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return [];
        }

        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    private Uri ResolveBaseUri(ChannelAccountConfig account)
    {
        var raw = account.BaseUrl is not null
            ? account.BaseUrl.ToString()
            : options.Value.DefaultBaseUrl;

        return OutboundUrlValidator.ValidateAndParse(raw, options.Value.AllowLocalEndpoints);
    }
}
