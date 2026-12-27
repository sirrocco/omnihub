using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Shopify;

internal static class ShopifyMapper
{
    public const string Channel = "shopify";

    public static CanonicalOrderEvent ToCanonicalOrder(
        TenantId tenantId,
        ShopifyOrderDto dto,
        string? rawPayload = null)
    {
        var externalOrderId = dto.Id.ToString(CultureInfo.InvariantCulture);
        var currency = dto.Currency.Trim().ToUpperInvariant();

        var lines = dto.LineItems
            .Select(li =>
            {
                var sku = !string.IsNullOrWhiteSpace(li.Sku)
                    ? li.Sku.Trim()
                    : $"SHOPIFY-VAR-{li.VariantId?.ToString(CultureInfo.InvariantCulture) ?? "UNKNOWN"}";
                var price = decimal.TryParse(li.Price, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0m;
                return new CanonicalOrderLine(sku, li.Quantity, price, currency);
            })
            .ToArray();

        return new CanonicalOrderEvent(
            tenantId,
            Channel,
            externalOrderId,
            IdempotencyKey: $"{tenantId}:{Channel}:{externalOrderId}",
            lines,
            rawPayload);
    }
}

internal sealed class ShopifyChannelAdapter(
    IHttpClientFactory httpClientFactory,
    ShopifyRateLimiter rateLimiter,
    IOptions<ShopifyOptions> options) : IOrderProvider, IListingPublisher
{
    public string ChannelId => ShopifyMapper.Channel;

    public Task<CanonicalOrderEvent> ParseWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        CancellationToken ct = default)
    {
        var secret = options.Value.WebhookSecret;
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new UnauthorizedAccessException("Shopify webhook secret is not configured.");
        }

        // Shopify signs webhook bodies using Base64-encoded HMAC-SHA256 in X-Shopify-Hmac-Sha256.
        var expectedHash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), rawBody.Span);
        byte[] providedHash;
        try
        {
            providedHash = Convert.FromBase64String(signatureHeader.Trim());
        }
        catch (FormatException)
        {
            throw new UnauthorizedAccessException("Invalid Shopify webhook HMAC signature format.");
        }

        if (providedHash.Length != expectedHash.Length ||
            !CryptographicOperations.FixedTimeEquals(providedHash, expectedHash))
        {
            throw new UnauthorizedAccessException("Invalid Shopify webhook HMAC signature.");
        }

        var dto = JsonSerializer.Deserialize(rawBody.Span, ShopifyJsonContext.Default.ShopifyOrderDto)
            ?? throw new InvalidOperationException("Failed to deserialize Shopify webhook order payload.");

        return Task.FromResult(ShopifyMapper.ToCanonicalOrder(tenantId, dto, Encoding.UTF8.GetString(rawBody.Span)));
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
            throw new InvalidOperationException("Per-tenant Shopify rate limit exceeded while polling orders.");
        }

        var client = httpClientFactory.CreateClient(ShopifyConnectorRegistration.ReadClientName);
        var path = $"/admin/api/{options.Value.ApiVersion}/orders.json?status=any&limit=50&order=updated_at+asc&updated_at_min={Uri.EscapeDataString(cursor.Value)}";

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var parsed = await response.Content.ReadFromJsonAsync(ShopifyJsonContext.Default.ShopifyOrdersListResponse, ct)
            .ConfigureAwait(false);

        var items = parsed?.Orders ?? [];
        var canonical = items.Select(o => ShopifyMapper.ToCanonicalOrder(tenantId, o)).ToArray();
        var nextCursor = items.Count > 0 ? items[^1].UpdatedAt : cursor.Value;

        return new OrderPollPage(canonical, new SyncCursor(nextCursor));
    }

    public Task<ListingSyncOutcome> PushStockAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        long availableQty,
        CancellationToken ct = default)
    {
        if (!long.TryParse(externalListingId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var inventoryItemId))
        {
            return Task.FromResult<ListingSyncOutcome>(new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.ValidationFailed,
                "Shopify inventory item ID must be numeric."));
        }

        var body = new ShopifyInventorySetRequest(
            options.Value.DefaultLocationId,
            inventoryItemId,
            Math.Max(0, availableQty));

        return SendUpdateAsync(
            tenantId,
            channelAccountId,
            HttpMethod.Post,
            $"/admin/api/{options.Value.ApiVersion}/inventory_levels/set.json",
            body,
            ShopifyJsonContext.Default.ShopifyInventorySetRequest,
            ct);
    }

    public Task<ListingSyncOutcome> PushPriceAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        decimal price,
        string currency,
        CancellationToken ct = default)
    {
        if (!long.TryParse(externalListingId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var variantId))
        {
            return Task.FromResult<ListingSyncOutcome>(new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.ValidationFailed,
                "Shopify variant ID must be numeric."));
        }

        var body = new ShopifyVariantPriceUpdateRequest(
            new ShopifyVariantPriceBody(variantId, price.ToString("F2", CultureInfo.InvariantCulture)));

        return SendUpdateAsync(
            tenantId,
            channelAccountId,
            HttpMethod.Put,
            $"/admin/api/{options.Value.ApiVersion}/variants/{variantId}.json",
            body,
            ShopifyJsonContext.Default.ShopifyVariantPriceUpdateRequest,
            ct);
    }

    public Task<ListingSyncOutcome> PushTrackingAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalOrderId,
        string carrierCode,
        string trackingNumber,
        CancellationToken ct = default)
    {
        var body = new ShopifyCreateFulfillmentRequest(
            new ShopifyFulfillmentBody(
                NotifyCustomer: true,
                new ShopifyFulfillmentTrackingInfo(carrierCode, trackingNumber)));

        return SendUpdateAsync(
            tenantId,
            channelAccountId,
            HttpMethod.Post,
            $"/admin/api/{options.Value.ApiVersion}/orders/{Uri.EscapeDataString(externalOrderId)}/fulfillments.json",
            body,
            ShopifyJsonContext.Default.ShopifyCreateFulfillmentRequest,
            ct);
    }

    private async Task<ListingSyncOutcome> SendUpdateAsync<TBody>(
        TenantId tenantId,
        string channelAccountId,
        HttpMethod method,
        string relativePath,
        TBody body,
        JsonTypeInfo<TBody> jsonTypeInfo,
        CancellationToken ct)
    {
        using var lease = await rateLimiter.AcquireAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter);
            return new ListingSyncOutcome.RetryableFailure(retryAfter, "Local per-tenant Shopify rate limit reached.");
        }

        var client = httpClientFactory.CreateClient(ShopifyConnectorRegistration.ReadClientName);
        using var request = new HttpRequestMessage(method, new Uri(relativePath, UriKind.Relative))
        {
            Content = JsonContent.Create(body, jsonTypeInfo),
        };

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);

        return response.StatusCode switch
        {
            >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => new ListingSyncOutcome.Updated(),
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new ListingSyncOutcome.AlreadyEnded(),
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => new ListingSyncOutcome.RetryableFailure(
                response.Headers.RetryAfter?.Delta,
                $"Shopify returned {(int)response.StatusCode}."),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.Unauthorized,
                "Shopify Admin API access token rejected."),
            _ => new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.ValidationFailed,
                $"Shopify rejected request with status {(int)response.StatusCode}."),
        };
    }
}
