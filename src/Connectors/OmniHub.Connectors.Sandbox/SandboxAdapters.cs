using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Sandbox;

internal static class SandboxMapper
{
    public const string Channel = "sandbox-marketplace";

    public static CanonicalOrderEvent ToCanonicalOrder(
        TenantId tenantId,
        SandboxOrderPayload payload,
        string? rawPayload = null)
    {
        var idempotencyKey = $"{tenantId}:{Channel}:{payload.OrderId}";
        var lines = payload.Items
            .Select(i => new CanonicalOrderLine(i.OfferSku, i.Qty, i.UnitPrice, i.Currency.ToUpperInvariant()))
            .ToArray();

        return new CanonicalOrderEvent(tenantId, Channel, payload.OrderId, idempotencyKey, lines, rawPayload);
    }

    public static LabelCreationOutcome.Created ToCreatedLabel(SandboxLabelResponse dto)
    {
        var format = string.Equals(dto.Format, "ZPL", StringComparison.OrdinalIgnoreCase)
            ? LabelFormat.Zpl
            : LabelFormat.Pdf;

        return new LabelCreationOutcome.Created(
            dto.TrackingNumber,
            Convert.FromBase64String(dto.LabelBase64),
            format,
            dto.CarrierReference);
    }
}

internal sealed class SandboxMarketplaceAdapter(
    IHttpClientFactory httpClientFactory,
    SandboxRateLimiter rateLimiter,
    IOptions<SandboxOptions> options) : IOrderProvider, IListingPublisher
{
    public string ChannelId => SandboxMapper.Channel;

    public Task<CanonicalOrderEvent> ParseWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        CancellationToken ct = default)
    {
        var secretBytes = Encoding.UTF8.GetBytes(options.Value.WebhookSecret);
        var expectedHash = HMACSHA256.HashData(secretBytes, rawBody.Span);
        var expectedHex = Convert.ToHexStringLower(expectedHash);

        var providedBytes = Encoding.UTF8.GetBytes(signatureHeader.Trim().ToLowerInvariant());
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHex);

        if (providedBytes.Length != expectedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
        {
            throw new UnauthorizedAccessException("Invalid webhook HMAC signature.");
        }

        var payload = JsonSerializer.Deserialize(rawBody.Span, SandboxJsonContext.Default.SandboxOrderPayload)
            ?? throw new InvalidOperationException("Failed to deserialize sandbox webhook payload.");

        var rawText = Encoding.UTF8.GetString(rawBody.Span);
        return Task.FromResult(SandboxMapper.ToCanonicalOrder(tenantId, payload, rawText));
    }

    public async Task<OrderPollPage> PollOrdersSinceAsync(
        TenantId tenantId,
        string channelAccountId,
        SyncCursor cursor,
        CancellationToken ct = default)
    {
        using var lease = await rateLimiter.AcquireAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            throw new InvalidOperationException("Per-tenant rate limit exceeded while polling orders.");
        }

        var client = httpClientFactory.CreateClient(SandboxConnectorRegistration.ReadClientName);
        using var response = await client.GetAsync(
            new Uri($"/api/orders?cursor={Uri.EscapeDataString(cursor.Value)}", UriKind.Relative),
            ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var page = await response.Content.ReadFromJsonAsync(
            SandboxJsonContext.Default.SandboxPollResponse, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Empty poll response from sandbox marketplace.");

        var orders = page.Orders
            .Select(o => SandboxMapper.ToCanonicalOrder(tenantId, o))
            .ToArray();

        return new OrderPollPage(orders, new SyncCursor(page.NextCursor));
    }

    public Task<ListingSyncOutcome> PushStockAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        long availableQty,
        CancellationToken ct = default) =>
        SendListingUpdateAsync(
            tenantId,
            channelAccountId,
            $"/api/listings/{Uri.EscapeDataString(externalListingId)}/stock",
            new SandboxStockUpdateRequest(availableQty),
            SandboxJsonContext.Default.SandboxStockUpdateRequest,
            ct);

    public Task<ListingSyncOutcome> PushPriceAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        decimal price,
        string currency,
        CancellationToken ct = default) =>
        SendListingUpdateAsync(
            tenantId,
            channelAccountId,
            $"/api/listings/{Uri.EscapeDataString(externalListingId)}/price",
            new SandboxPriceUpdateRequest(price, currency.ToUpperInvariant()),
            SandboxJsonContext.Default.SandboxPriceUpdateRequest,
            ct);

    public Task<ListingSyncOutcome> PushTrackingAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalOrderId,
        string carrierCode,
        string trackingNumber,
        CancellationToken ct = default) =>
        SendListingUpdateAsync(
            tenantId,
            channelAccountId,
            $"/api/orders/{Uri.EscapeDataString(externalOrderId)}/tracking",
            new SandboxTrackingUpdateRequest(carrierCode, trackingNumber),
            SandboxJsonContext.Default.SandboxTrackingUpdateRequest,
            ct);

    private async Task<ListingSyncOutcome> SendListingUpdateAsync<TBody>(
        TenantId tenantId,
        string channelAccountId,
        string relativePath,
        TBody body,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TBody> jsonTypeInfo,
        CancellationToken ct)
    {
        using var lease = await rateLimiter.AcquireAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter);
            return new ListingSyncOutcome.RetryableFailure(retryAfter, "Local per-tenant rate limit reached.");
        }

        var client = httpClientFactory.CreateClient(SandboxConnectorRegistration.ReadClientName);
        using var response = await client.PutAsJsonAsync(new Uri(relativePath, UriKind.Relative), body, jsonTypeInfo, ct)
            .ConfigureAwait(false);

        return response.StatusCode switch
        {
            >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => new ListingSyncOutcome.Updated(),
            // APOSD Ch. 10: Define "listing already ended" out of existence as an idempotent reconciled state.
            HttpStatusCode.Gone or HttpStatusCode.NotFound => new ListingSyncOutcome.AlreadyEnded(),
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => new ListingSyncOutcome.RetryableFailure(
                response.Headers.RetryAfter?.Delta,
                $"Upstream returned {(int)response.StatusCode}"),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.Unauthorized,
                "Marketplace credentials rejected."),
            _ => new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.ValidationFailed,
                $"Marketplace rejected update with status {(int)response.StatusCode}."),
        };
    }
}

internal sealed class SandboxCarrierGateway(
    IHttpClientFactory httpClientFactory,
    SandboxRateLimiter rateLimiter) : ICarrierGateway
{
    public string CarrierCode => "sandbox-courier";

    public async Task<LabelCreationOutcome> CreateLabelAsync(
        CanonicalShipmentRequest request,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        using var lease = await rateLimiter.AcquireAsync(request.TenantId, request.ChannelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter);
            return new LabelCreationOutcome.RetryableFailure(retryAfter, "Local per-tenant carrier rate limit reached.");
        }

        var client = httpClientFactory.CreateClient(SandboxConnectorRegistration.SideEffectClientName);
        var payload = new SandboxCreateLabelRequest(
            idempotencyKey,
            request.OrderId,
            request.RecipientName,
            request.Street,
            request.PostalCode,
            request.City,
            request.CountryCode,
            request.WeightKg);

        try
        {
            using var response = await client.PostAsJsonAsync(
                new Uri("/api/shipments/labels", UriKind.Relative),
                payload,
                SandboxJsonContext.Default.SandboxCreateLabelRequest,
                ct).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                var dto = await response.Content.ReadFromJsonAsync(
                    SandboxJsonContext.Default.SandboxLabelResponse, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Empty label response from carrier.");
                return SandboxMapper.ToCreatedLabel(dto);
            }

            return response.StatusCode switch
            {
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                    new LabelCreationOutcome.RetryableFailure(
                        response.Headers.RetryAfter?.Delta,
                        $"Carrier returned {(int)response.StatusCode}."),
                HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity =>
                    new LabelCreationOutcome.RejectedPermanent(
                        CarrierErrorCode.ValidationFailed,
                        $"Carrier rejected shipment parameters ({(int)response.StatusCode})."),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    new LabelCreationOutcome.RejectedPermanent(
                        CarrierErrorCode.Unauthorized,
                        "Carrier authentication rejected."),
                _ => new LabelCreationOutcome.UncertainTimeout(
                    idempotencyKey,
                    $"Unexpected carrier status {(int)response.StatusCode}; reconcile before retrying."),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // DDIA Ch. 8: Timeout after request dispatch is uncertain—never auto-retry a billable label.
            return new LabelCreationOutcome.UncertainTimeout(
                idempotencyKey,
                "Carrier request timed out; must reconcile before creating a new label.");
        }
        catch (HttpRequestException ex)
        {
            return new LabelCreationOutcome.UncertainTimeout(
                idempotencyKey,
                $"Transport error during label creation: {ex.Message}");
        }
    }

    public async Task<LabelReconciliationOutcome> ReconcileLabelAsync(
        TenantId tenantId,
        string channelAccountId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        using var lease = await rateLimiter.AcquireAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter);
            return new LabelReconciliationOutcome.RetryableFailure(retryAfter, "Local rate limit reached.");
        }

        var client = httpClientFactory.CreateClient(SandboxConnectorRegistration.ReadClientName);
        using var response = await client.GetAsync(
            new Uri($"/api/shipments/labels/by-key/{Uri.EscapeDataString(idempotencyKey)}", UriKind.Relative),
            ct).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            var dto = await response.Content.ReadFromJsonAsync(
                SandboxJsonContext.Default.SandboxLabelResponse, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Empty reconciliation response.");
            return new LabelReconciliationOutcome.Found(SandboxMapper.ToCreatedLabel(dto));
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new LabelReconciliationOutcome.ConfirmedNotCreated();
        }

        return new LabelReconciliationOutcome.RetryableFailure(
            response.Headers.RetryAfter?.Delta,
            $"Reconciliation returned {(int)response.StatusCode}.");
    }
}
