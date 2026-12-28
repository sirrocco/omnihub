using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Logging;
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
        var externalOrderId = dto.Id.Trim();
        var currency = !string.IsNullOrWhiteSpace(dto.Currency) && dto.Currency.Trim().Length == 3
            ? dto.Currency.Trim().ToUpperInvariant()
            : "USD";

        var lines = dto.LineItems
            .Select(li =>
            {
                var sku = !string.IsNullOrWhiteSpace(li.Sku)
                    ? li.Sku.Trim()
                    : $"SHOPIFY-VAR-{(!string.IsNullOrWhiteSpace(li.VariantId) ? li.VariantId.Trim() : "UNKNOWN")}";
                var price = decimal.TryParse(li.Price, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0m;
                return new CanonicalOrderLine(sku, li.Quantity, price, currency);
            })
            .ToArray();

        var totalAmount = decimal.TryParse(dto.TotalPrice, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedTotal)
            ? parsedTotal
            : lines.Sum(l => l.UnitPrice * l.Quantity);

        DateTimeOffset? placedAt = DateTimeOffset.TryParse(dto.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedCreatedAt)
            ? parsedCreatedAt.ToUniversalTime()
            : null;

        var customerName = FirstNonEmpty(
            dto.ShippingAddress?.Name,
            string.Join(" ", new[] { dto.Customer?.FirstName, dto.Customer?.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))));
        var customerEmail = FirstNonEmpty(dto.Email, dto.Customer?.Email);
        var customerPhone = FirstNonEmpty(dto.ShippingAddress?.Phone, dto.Phone, dto.Customer?.Phone);

        var shippingAddress = dto.ShippingAddress is null
            ? null
            : new CanonicalShippingAddress(
                dto.ShippingAddress.Name?.Trim(),
                dto.ShippingAddress.Company?.Trim(),
                dto.ShippingAddress.Address1?.Trim(),
                dto.ShippingAddress.Address2?.Trim(),
                dto.ShippingAddress.City?.Trim(),
                dto.ShippingAddress.Province?.Trim(),
                dto.ShippingAddress.Zip?.Trim(),
                dto.ShippingAddress.Country?.Trim(),
                dto.ShippingAddress.Phone?.Trim());

        var paymentMethod = dto.PaymentGatewayNames is { Count: > 0 }
            ? string.Join(", ", dto.PaymentGatewayNames.Where(g => !string.IsNullOrWhiteSpace(g)))
            : null;

        var isCod = IsCashOnDeliveryGateway(paymentMethod, dto.FinancialStatus);
        var isCancelled = !string.IsNullOrWhiteSpace(dto.CancelledAt);

        var latestFulfillment = dto.Fulfillments?
            .LastOrDefault(f => !string.Equals(f.Status, "cancelled", StringComparison.OrdinalIgnoreCase));
        var trackingNumber = latestFulfillment?.TrackingNumber?.Trim();
        var carrierCode = latestFulfillment?.TrackingCompany?.Trim();
        var isFulfilled = string.Equals(dto.FulfillmentStatus, "fulfilled", StringComparison.OrdinalIgnoreCase)
                          || !string.IsNullOrWhiteSpace(trackingNumber);

        return new CanonicalOrderEvent(
            tenantId,
            Channel,
            externalOrderId,
            IdempotencyKey: $"{tenantId}:{Channel}:{externalOrderId}",
            lines,
            rawPayload,
            ExternalOrderNumber: dto.Name?.Trim(),
            PlacedAt: placedAt,
            CustomerName: customerName,
            CustomerEmail: customerEmail,
            CustomerPhone: customerPhone,
            ShippingAddress: shippingAddress,
            TotalAmount: totalAmount,
            Currency: currency,
            FinancialStatus: dto.FinancialStatus?.Trim().ToLowerInvariant(),
            PaymentMethod: paymentMethod,
            IsCashOnDelivery: isCod,
            CustomerNote: string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim(),
            IsCancelled: isCancelled,
            CancelReason: string.IsNullOrWhiteSpace(dto.CancelReason) ? null : dto.CancelReason.Trim(),
            IsFulfilled: isFulfilled,
            CarrierCode: string.IsNullOrWhiteSpace(carrierCode) ? null : carrierCode,
            TrackingNumber: string.IsNullOrWhiteSpace(trackingNumber) ? null : trackingNumber);
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static bool IsCashOnDeliveryGateway(string? paymentMethod, string? financialStatus)
    {
        if (!string.IsNullOrWhiteSpace(paymentMethod))
        {
            if (paymentMethod.Contains("ramburs", StringComparison.OrdinalIgnoreCase) ||
                paymentMethod.Contains("cash on delivery", StringComparison.OrdinalIgnoreCase) ||
                paymentMethod.Contains("cod", StringComparison.OrdinalIgnoreCase) ||
                paymentMethod.Contains("livrare", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return string.Equals(financialStatus, "pending", StringComparison.OrdinalIgnoreCase) &&
               string.IsNullOrWhiteSpace(paymentMethod);
    }
}

internal sealed partial class ShopifyChannelAdapter(
    IHttpClientFactory httpClientFactory,
    IChannelAccountConfigResolver configResolver,
    ShopifyRateLimiter rateLimiter,
    ShopifyTokenCache tokenCache,
    ILogger<ShopifyChannelAdapter> logger,
    IOptions<ShopifyOptions> options) : IOrderProvider, IListingPublisher, IListingCatalogProvider
{
    public string ChannelId => ShopifyMapper.Channel;

    public async Task<CanonicalOrderEvent> ParseWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        CancellationToken ct = default)
    {
        var account = await configResolver.GetRequiredConfigAsync(tenantId, ChannelId, channelAccountId, ct).ConfigureAwait(false);
        var signingSecret = !string.IsNullOrWhiteSpace(account.WebhookSecret)
            ? account.WebhookSecret
            : account.Secrets?.GetValueOrDefault("clientSecret");

        if (string.IsNullOrWhiteSpace(signingSecret))
        {
            throw new UnauthorizedAccessException("Shopify webhook secret is not configured for this store account.");
        }

        // Shopify signs webhook bodies using Base64-encoded HMAC-SHA256 in X-Shopify-Hmac-Sha256.
        var expectedHash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret), rawBody.Span);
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

        return ShopifyMapper.ToCanonicalOrder(tenantId, dto, Encoding.UTF8.GetString(rawBody.Span));
    }

    public async Task<OrderPollPage> PollOrdersSinceAsync(
        TenantId tenantId,
        string channelAccountId,
        SyncCursor cursor,
        CancellationToken ct = default)
    {
        var account = await configResolver.GetRequiredConfigAsync(tenantId, ChannelId, channelAccountId, ct).ConfigureAwait(false);
        var baseUri = OutboundUrlValidator.ValidateAndParse(account.BaseUrl.ToString(), options.Value.AllowLocalEndpoints);

        using var lease = await rateLimiter.AcquireAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            throw new InvalidOperationException("Per-tenant Shopify rate limit exceeded while polling orders.");
        }

        var requestUri = new Uri(
            baseUri,
            $"/admin/api/{options.Value.ApiVersion}/orders.json?status=any&limit=250&order=updated_at+asc&updated_at_min={Uri.EscapeDataString(cursor.Value)}");

        var accessToken = await tokenCache.ResolveAccessTokenAsync(account, baseUri, ct).ConfigureAwait(false);
        var client = httpClientFactory.CreateClient(ShopifyConnectorRegistration.ReadClientName);
        using var request = CreateAuthenticatedRequest(HttpMethod.Get, requestUri, accessToken);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errorSummary = await ShopifyTokenCache.ReadSafeShopifyErrorAsync(response, ct).ConfigureAwait(false);
            LogOrdersPollFailed(logger, tenantId, channelAccountId, baseUri.Host, (int)response.StatusCode, errorSummary);
            throw new ConnectorOperationException(
                $"Shopify orders sync failed (HTTP {(int)response.StatusCode}): {errorSummary}",
                (int)response.StatusCode);
        }

        var parsed = await response.Content.ReadFromJsonAsync(ShopifyJsonContext.Default.ShopifyOrdersListResponse, ct)
            .ConfigureAwait(false);

        var items = parsed?.Orders ?? [];
        var canonical = items.Select(o => ShopifyMapper.ToCanonicalOrder(tenantId, o)).ToArray();
        var nextCursor = items.Count > 0 && !string.IsNullOrWhiteSpace(items[^1].UpdatedAt)
            ? items[^1].UpdatedAt!
            : cursor.Value;

        return new OrderPollPage(canonical, new SyncCursor(nextCursor));
    }

    public async Task<ChannelListingPage> FetchListingsPageAsync(
        TenantId tenantId,
        string channelAccountId,
        SyncCursor? cursor = null,
        CancellationToken ct = default)
    {
        const int pageSize = 250;
        var account = await configResolver.GetRequiredConfigAsync(tenantId, ChannelId, channelAccountId, ct).ConfigureAwait(false);
        var baseUri = OutboundUrlValidator.ValidateAndParse(account.BaseUrl.ToString(), options.Value.AllowLocalEndpoints);

        using var lease = await rateLimiter.AcquireAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            throw new ConnectorOperationException("Per-tenant Shopify rate limit exceeded while syncing listings.", 429);
        }

        // Shopify sorts products.json alphabetically by title unless since_id is explicitly provided;
        // always pass since_id=0 on page 1 so keyset pagination stays strictly ordered by id ASC.
        var sinceId = cursor is not null && !string.IsNullOrWhiteSpace(cursor.Value)
            ? cursor.Value.Trim()
            : "0";
        var path = $"/admin/api/{options.Value.ApiVersion}/products.json?limit={pageSize}&since_id={Uri.EscapeDataString(sinceId)}&fields=id,title,variants";

        var requestUri = new Uri(baseUri, path);
        var accessToken = await tokenCache.ResolveAccessTokenAsync(account, baseUri, ct).ConfigureAwait(false);
        var client = httpClientFactory.CreateClient(ShopifyConnectorRegistration.ReadClientName);
        using var request = CreateAuthenticatedRequest(HttpMethod.Get, requestUri, accessToken);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errorSummary = await ShopifyTokenCache.ReadSafeShopifyErrorAsync(response, ct).ConfigureAwait(false);
            LogProductsSyncFailed(logger, tenantId, channelAccountId, baseUri.Host, (int)response.StatusCode, errorSummary);
            throw new ConnectorOperationException(
                $"Shopify catalog sync failed (HTTP {(int)response.StatusCode}): {errorSummary}",
                (int)response.StatusCode);
        }

        var parsed = await response.Content.ReadFromJsonAsync(ShopifyJsonContext.Default.ShopifyProductsListResponse, ct)
            .ConfigureAwait(false);

        var products = parsed?.Products ?? [];
        var currency = account.Settings?.TryGetValue("currency", out var configuredCurrency) == true &&
                       !string.IsNullOrWhiteSpace(configuredCurrency)
            ? configuredCurrency.Trim().ToUpperInvariant()
            : "USD";

        var listings = new List<CanonicalChannelListing>();
        foreach (var product in products)
        {
            foreach (var variant in product.Variants)
            {
                var externalSku = !string.IsNullOrWhiteSpace(variant.Sku)
                    ? variant.Sku.Trim()
                    : $"SHOPIFY-VAR-{variant.Id.Trim()}";

                var title = string.IsNullOrWhiteSpace(variant.Title) ||
                            string.Equals(variant.Title, "Default Title", StringComparison.OrdinalIgnoreCase)
                    ? product.Title.Trim()
                    : $"{product.Title.Trim()} - {variant.Title.Trim()}";

                var price = decimal.TryParse(variant.Price, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedPrice)
                    ? parsedPrice
                    : 0m;

                listings.Add(new CanonicalChannelListing(
                    ExternalListingId: variant.InventoryItemId.Trim(),
                    ExternalSku: externalSku,
                    Title: title,
                    Price: price,
                    Currency: currency,
                    ChannelStock: variant.InventoryQuantity,
                    Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["productId"] = product.Id.Trim(),
                        ["variantId"] = variant.Id.Trim(),
                        ["inventoryItemId"] = variant.InventoryItemId.Trim(),
                    }));
            }
        }

        var nextCursor = products.Count >= pageSize
            ? new SyncCursor(products[^1].Id.Trim())
            : null;

        return new ChannelListingPage(listings, nextCursor);
    }

    public async Task<ListingSyncOutcome> PushStockAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        long availableQty,
        CancellationToken ct = default)
    {
        if (!long.TryParse(externalListingId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var inventoryItemId))
        {
            return new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.ValidationFailed,
                "Shopify inventory item ID must be numeric.");
        }

        var account = await configResolver.GetRequiredConfigAsync(tenantId, ChannelId, channelAccountId, ct).ConfigureAwait(false);
        if (account.Settings is null ||
            !account.Settings.TryGetValue("locationId", out var rawLocationId) ||
            !long.TryParse(rawLocationId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var locationId))
        {
            return new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.ValidationFailed,
                "Shopify store account is missing a valid numeric 'locationId' setting.");
        }

        var body = new ShopifyInventorySetRequest(locationId, inventoryItemId, Math.Max(0, availableQty));
        return await SendUpdateAsync(
            account,
            HttpMethod.Post,
            $"/admin/api/{options.Value.ApiVersion}/inventory_levels/set.json",
            body,
            ShopifyJsonContext.Default.ShopifyInventorySetRequest,
            ct).ConfigureAwait(false);
    }

    public async Task<ListingSyncOutcome> PushPriceAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        decimal price,
        string currency,
        CancellationToken ct = default)
    {
        if (!long.TryParse(externalListingId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var variantId))
        {
            return new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.ValidationFailed,
                "Shopify variant ID must be numeric.");
        }

        var account = await configResolver.GetRequiredConfigAsync(tenantId, ChannelId, channelAccountId, ct).ConfigureAwait(false);
        var body = new ShopifyVariantPriceUpdateRequest(
            new ShopifyVariantPriceBody(variantId, price.ToString("F2", CultureInfo.InvariantCulture)));

        return await SendUpdateAsync(
            account,
            HttpMethod.Put,
            $"/admin/api/{options.Value.ApiVersion}/variants/{variantId}.json",
            body,
            ShopifyJsonContext.Default.ShopifyVariantPriceUpdateRequest,
            ct).ConfigureAwait(false);
    }

    public async Task<ListingSyncOutcome> PushTrackingAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalOrderId,
        string carrierCode,
        string trackingNumber,
        CancellationToken ct = default)
    {
        var account = await configResolver.GetRequiredConfigAsync(tenantId, ChannelId, channelAccountId, ct).ConfigureAwait(false);
        var body = new ShopifyCreateFulfillmentRequest(
            new ShopifyFulfillmentBody(
                NotifyCustomer: true,
                new ShopifyFulfillmentTrackingInfo(carrierCode, trackingNumber)));

        return await SendUpdateAsync(
            account,
            HttpMethod.Post,
            $"/admin/api/{options.Value.ApiVersion}/orders/{Uri.EscapeDataString(externalOrderId)}/fulfillments.json",
            body,
            ShopifyJsonContext.Default.ShopifyCreateFulfillmentRequest,
            ct).ConfigureAwait(false);
    }

    private async Task<ListingSyncOutcome> SendUpdateAsync<TBody>(
        ChannelAccountConfig account,
        HttpMethod method,
        string relativePath,
        TBody body,
        JsonTypeInfo<TBody> jsonTypeInfo,
        CancellationToken ct)
    {
        var baseUri = OutboundUrlValidator.ValidateAndParse(account.BaseUrl.ToString(), options.Value.AllowLocalEndpoints);

        using var lease = await rateLimiter.AcquireAsync(account.TenantId, account.ChannelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter);
            return new ListingSyncOutcome.RetryableFailure(retryAfter, "Local per-tenant Shopify rate limit reached.");
        }

        var accessToken = await tokenCache.ResolveAccessTokenAsync(account, baseUri, ct).ConfigureAwait(false);
        var client = httpClientFactory.CreateClient(ShopifyConnectorRegistration.ReadClientName);
        using var request = CreateAuthenticatedRequest(method, new Uri(baseUri, relativePath), accessToken);
        request.Content = JsonContent.Create(body, jsonTypeInfo);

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

    private static HttpRequestMessage CreateAuthenticatedRequest(HttpMethod method, Uri requestUri, string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new UnauthorizedAccessException("Shopify store account access token is not configured.");
        }

        var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Add("X-Shopify-Access-Token", accessToken);
        return request;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Shopify orders poll failed for TenantId={TenantId} AccountId={AccountId} Host={Host} Status={StatusCode} Error={ErrorSummary}")]
    private static partial void LogOrdersPollFailed(
        ILogger logger,
        TenantId tenantId,
        string accountId,
        string host,
        int statusCode,
        string errorSummary);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Shopify products sync failed for TenantId={TenantId} AccountId={AccountId} Host={Host} Status={StatusCode} Error={ErrorSummary}")]
    private static partial void LogProductsSyncFailed(
        ILogger logger,
        TenantId tenantId,
        string accountId,
        string host,
        int statusCode,
        string errorSummary);
}
