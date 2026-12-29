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
    IOptions<ShopifyOptions> options) : IOrderProvider, IListingPublisher, IListingCatalogProvider, IInventoryWebhookProvider
{
    public string ChannelId => ShopifyMapper.Channel;

    public string WebhookSignatureHeaderName => "X-Shopify-Hmac-Sha256";

    public string? WebhookTopicHeaderName => "X-Shopify-Topic";

    public bool CanHandleInventoryWebhook(string? webhookTopic) =>
        string.Equals(webhookTopic?.Trim(), "inventory_levels/update", StringComparison.OrdinalIgnoreCase);

    public async Task<CanonicalInventoryLevelEvent?> ParseInventoryWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        string? webhookTopic,
        CancellationToken ct = default)
    {
        var account = await configResolver.GetRequiredConfigAsync(tenantId, ChannelId, channelAccountId, ct).ConfigureAwait(false);
        VerifyWebhookSignature(account, rawBody.Span, signatureHeader);

        // Echo-loop guard (DDIA): only ingest inbound stock updates when this store is configured as PullFromChannel.
        if (account.GetStockSyncMode() != StockSyncMode.PullFromChannel)
        {
            return null;
        }

        var dto = JsonSerializer.Deserialize(rawBody.Span, ShopifyJsonContext.Default.ShopifyInventoryLevelWebhookDto);
        if (dto is null || string.IsNullOrWhiteSpace(dto.InventoryItemId) || !dto.Available.HasValue)
        {
            return null;
        }

        // If a specific locationId is configured on the store account, ignore inventory updates for other locations.
        if (account.Settings is not null &&
            account.Settings.TryGetValue("locationId", out var configuredLoc) &&
            !string.IsNullOrWhiteSpace(configuredLoc) &&
            !string.IsNullOrWhiteSpace(dto.LocationId) &&
            !string.Equals(configuredLoc.Trim(), dto.LocationId.Trim(), StringComparison.Ordinal))
        {
            return null;
        }

        var clampedQty = Math.Max(0, dto.Available.Value);
        var eventId = string.IsNullOrWhiteSpace(dto.UpdatedAt)
            ? $"{dto.InventoryItemId}:{clampedQty}"
            : $"{dto.InventoryItemId}:{dto.UpdatedAt.Trim()}";

        return new CanonicalInventoryLevelEvent(
            tenantId,
            ChannelId,
            channelAccountId,
            dto.InventoryItemId.Trim(),
            clampedQty,
            eventId);
    }

    public Task<CanonicalOrderEvent> ParseWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        CancellationToken ct = default) =>
        ParseWebhookAsync(tenantId, channelAccountId, rawBody, signatureHeader, webhookTopic: null, ct);

    public async Task<CanonicalOrderEvent> ParseWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        string? webhookTopic,
        CancellationToken ct = default)
    {
        var account = await configResolver.GetRequiredConfigAsync(tenantId, ChannelId, channelAccountId, ct).ConfigureAwait(false);
        VerifyWebhookSignature(account, rawBody.Span, signatureHeader);

        var dto = JsonSerializer.Deserialize(rawBody.Span, ShopifyJsonContext.Default.ShopifyOrderDto)
            ?? throw new InvalidOperationException("Failed to deserialize Shopify webhook order payload.");

        var canonical = ShopifyMapper.ToCanonicalOrder(tenantId, dto, Encoding.UTF8.GetString(rawBody.Span));
        var normalizedTopic = webhookTopic?.Trim().ToLowerInvariant();
        if (string.Equals(normalizedTopic, "orders/cancelled", StringComparison.Ordinal))
        {
            canonical = canonical with { IsCancelled = true };
        }
        else if (string.Equals(normalizedTopic, "orders/fulfilled", StringComparison.Ordinal))
        {
            canonical = canonical with { IsFulfilled = true };
        }

        return canonical;
    }

    private static void VerifyWebhookSignature(ChannelAccountConfig account, ReadOnlySpan<byte> rawBody, string signatureHeader)
    {
        var signingSecret = !string.IsNullOrWhiteSpace(account.WebhookSecret)
            ? account.WebhookSecret
            : account.Secrets?.GetValueOrDefault("clientSecret");

        if (string.IsNullOrWhiteSpace(signingSecret))
        {
            throw new UnauthorizedAccessException("Shopify webhook secret is not configured for this store account.");
        }

        // Shopify signs webhook bodies using Base64-encoded HMAC-SHA256 in X-Shopify-Hmac-Sha256.
        var expectedHash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret), rawBody);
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

    private const string FetchVariantsWithOnHandQuery =
        """
        query FetchVariants($first: Int!, $after: String) {
          productVariants(first: $first, after: $after) {
            nodes {
              id
              sku
              displayName
              price
              inventoryQuantity
              inventoryItem {
                id
                inventoryLevels(first: 10) {
                  nodes {
                    quantities(names: ["on_hand"]) {
                      name
                      quantity
                    }
                  }
                }
              }
            }
            pageInfo {
              hasNextPage
              endCursor
            }
          }
        }
        """;

    private const string FetchVariantsFallbackQuery =
        """
        query FetchVariants($first: Int!, $after: String) {
          productVariants(first: $first, after: $after) {
            nodes {
              id
              sku
              displayName
              price
              inventoryQuantity
              inventoryItem {
                id
              }
            }
            pageInfo {
              hasNextPage
              endCursor
            }
          }
        }
        """;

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

        var accessToken = await tokenCache.ResolveAccessTokenAsync(account, baseUri, ct).ConfigureAwait(false);
        var graphqlUri = new Uri(baseUri, $"/admin/api/{options.Value.ApiVersion}/graphql.json");

        var parsed = await ExecuteVariantsQueryAsync(
            tenantId, channelAccountId, baseUri, graphqlUri, accessToken, FetchVariantsWithOnHandQuery, pageSize, cursor?.Value, ct)
            .ConfigureAwait(false);

        // If the Shopify app lacks the read_inventory scope, fall back gracefully to inventoryQuantity (available).
        if (parsed?.Errors is { Count: > 0 } &&
            parsed.Errors.Any(e => e.Message.Contains("Access denied", StringComparison.OrdinalIgnoreCase) ||
                                   e.Message.Contains("read_inventory", StringComparison.OrdinalIgnoreCase)))
        {
            LogOnHandScopeFallback(logger, tenantId, channelAccountId, baseUri.Host);
            parsed = await ExecuteVariantsQueryAsync(
                tenantId, channelAccountId, baseUri, graphqlUri, accessToken, FetchVariantsFallbackQuery, pageSize, cursor?.Value, ct)
                .ConfigureAwait(false);
        }

        var connection = parsed?.Data?.ProductVariants;
        var nodes = connection?.Nodes ?? [];
        var currency = account.Settings?.TryGetValue("currency", out var configuredCurrency) == true &&
                       !string.IsNullOrWhiteSpace(configuredCurrency)
            ? configuredCurrency.Trim().ToUpperInvariant()
            : "USD";

        var listings = new List<CanonicalChannelListing>(nodes.Count);
        foreach (var variant in nodes)
        {
            var variantId = ExtractNumericGidSuffix(variant.Id);
            var inventoryItemId = variant.InventoryItem is not null
                ? ExtractNumericGidSuffix(variant.InventoryItem.Id)
                : variantId;

            var externalSku = !string.IsNullOrWhiteSpace(variant.Sku)
                ? variant.Sku.Trim()
                : $"SHOPIFY-VAR-{variantId}";

            var title = variant.DisplayName.EndsWith(" - Default Title", StringComparison.OrdinalIgnoreCase)
                ? variant.DisplayName[..^" - Default Title".Length].Trim()
                : variant.DisplayName.Trim();

            var price = decimal.TryParse(variant.Price, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedPrice)
                ? parsedPrice
                : 0m;

            // Prefer true physical on_hand stock (includes unfulfilled orders) over available inventoryQuantity.
            long? stock = null;
            var levels = variant.InventoryItem?.InventoryLevels?.Nodes;
            if (levels is { Count: > 0 })
            {
                long onHandSum = 0;
                var foundOnHand = false;
                foreach (var level in levels)
                {
                    if (level.Quantities is null)
                    {
                        continue;
                    }

                    foreach (var q in level.Quantities)
                    {
                        if (string.Equals(q.Name, "on_hand", StringComparison.OrdinalIgnoreCase))
                        {
                            onHandSum += q.Quantity;
                            foundOnHand = true;
                        }
                    }
                }

                stock = foundOnHand ? onHandSum : variant.InventoryQuantity;
            }
            else
            {
                stock = variant.InventoryQuantity;
            }

            listings.Add(new CanonicalChannelListing(
                ExternalListingId: inventoryItemId,
                ExternalSku: externalSku,
                Title: title,
                Price: price,
                Currency: currency,
                ChannelStock: stock,
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["variantId"] = variantId,
                    ["inventoryItemId"] = inventoryItemId,
                }));
        }

        var nextCursor = connection?.PageInfo is { HasNextPage: true, EndCursor: not null } info
            ? new SyncCursor(info.EndCursor)
            : null;

        return new ChannelListingPage(listings, nextCursor);
    }

    private async Task<ShopifyGraphQlVariantsResponse?> ExecuteVariantsQueryAsync(
        TenantId tenantId,
        string channelAccountId,
        Uri baseUri,
        Uri graphqlUri,
        string accessToken,
        string query,
        int first,
        string? after,
        CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(ShopifyConnectorRegistration.ReadClientName);
        var payload = new ShopifyGraphQlRequest(query, new Dictionary<string, object?>
        {
            ["first"] = first,
            ["after"] = string.IsNullOrWhiteSpace(after) ? null : after,
        });

        using var request = CreateAuthenticatedRequest(HttpMethod.Post, graphqlUri, accessToken);
        request.Content = JsonContent.Create(payload, ShopifyJsonContext.Default.ShopifyGraphQlRequest);

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errorSummary = await ShopifyTokenCache.ReadSafeShopifyErrorAsync(response, ct).ConfigureAwait(false);
            LogProductsSyncFailed(logger, tenantId, channelAccountId, baseUri.Host, (int)response.StatusCode, errorSummary);
            throw new ConnectorOperationException(
                $"Shopify catalog sync failed (HTTP {(int)response.StatusCode}): {errorSummary}",
                (int)response.StatusCode);
        }

        return await response.Content
            .ReadFromJsonAsync(ShopifyJsonContext.Default.ShopifyGraphQlVariantsResponse, ct)
            .ConfigureAwait(false);
    }

    private static string ExtractNumericGidSuffix(string gid)
    {
        var trimmed = gid.Trim();
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..] : trimmed;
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
            ShopifyConnectorRegistration.SideEffectClientName,
            ct).ConfigureAwait(false);
    }

    private async Task<ListingSyncOutcome> SendUpdateAsync<TBody>(
        ChannelAccountConfig account,
        HttpMethod method,
        string relativePath,
        TBody body,
        JsonTypeInfo<TBody> jsonTypeInfo,
        CancellationToken ct) =>
        await SendUpdateAsync(
            account,
            method,
            relativePath,
            body,
            jsonTypeInfo,
            ShopifyConnectorRegistration.ReadClientName,
            ct).ConfigureAwait(false);

    private async Task<ListingSyncOutcome> SendUpdateAsync<TBody>(
        ChannelAccountConfig account,
        HttpMethod method,
        string relativePath,
        TBody body,
        JsonTypeInfo<TBody> jsonTypeInfo,
        string httpClientName,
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
        var client = httpClientFactory.CreateClient(httpClientName);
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

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Shopify app lacks read_inventory scope for TenantId={TenantId} AccountId={AccountId} Host={Host}; falling back to available inventoryQuantity instead of physical on_hand.")]
    private static partial void LogOnHandScopeFallback(
        ILogger logger,
        TenantId tenantId,
        string accountId,
        string host);
}
