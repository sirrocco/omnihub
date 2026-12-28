using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Connectors.Vendure;

internal static class VendureMapper
{
    public const string Channel = "vendure";

    public static CanonicalOrderEvent ToCanonicalOrder(
        TenantId tenantId,
        VendureOrderDto dto,
        string? rawPayload = null)
    {
        var currency = dto.CurrencyCode.ToUpperInvariant();
        // Vendure stores monetary values in minor currency units (cents).
        var lines = dto.Lines
            .Select(l => new CanonicalOrderLine(l.ProductVariant.Sku, l.Quantity, l.UnitPriceWithTax / 100m, currency))
            .ToArray();

        return new CanonicalOrderEvent(
            tenantId,
            Channel,
            dto.Code,
            IdempotencyKey: $"{tenantId}:{Channel}:{dto.Code}",
            lines,
            rawPayload);
    }
}

internal sealed class VendureChannelAdapter(
    IHttpClientFactory httpClientFactory,
    VendureRateLimiter rateLimiter,
    IOptions<VendureOptions> options,
    IChannelAccountConfigResolver? configResolver = null) : IOrderProvider, IListingPublisher, IListingCatalogProvider
{
    private const string PollOrdersQuery =
        """
        query PollOrders($updatedAfter: DateTime!) {
          orders(options: { filter: { updatedAt: { after: $updatedAfter } }, sort: { updatedAt: ASC }, take: 50 }) {
            items {
              code
              currencyCode
              updatedAt
              lines {
                quantity
                unitPriceWithTax
                productVariant { sku }
              }
            }
          }
        }
        """;

    private const string FetchVariantsQuery =
        """
        query FetchVariants($skip: Int!, $take: Int!) {
          productVariants(options: { skip: $skip, take: $take }) {
            totalItems
            items {
              id
              sku
              name
              priceWithTax
              currencyCode
              stockOnHand
            }
          }
        }
        """;

    private const string UpdateStockMutation =
        """
        mutation UpdateVariantStock($id: ID!, $stockOnHand: Int!) {
          updateProductVariants(input: [{ id: $id, stockOnHand: $stockOnHand }]) { id }
        }
        """;

    private const string UpdatePriceMutation =
        """
        mutation UpdateVariantPrice($id: ID!, $price: Int!) {
          updateProductVariants(input: [{ id: $id, price: $price }]) { id }
        }
        """;

    private const string PushTrackingMutation =
        """
        mutation AddTracking($orderCode: String!, $carrier: String!, $trackingCode: String!) {
          addFulfillmentToOrder(input: { orderCode: $orderCode, method: $carrier, trackingCode: $trackingCode }) { id }
        }
        """;

    public string ChannelId => VendureMapper.Channel;

    public string WebhookSignatureHeaderName => "X-Vendure-Signature";

    public async Task<CanonicalOrderEvent> ParseWebhookAsync(
        TenantId tenantId,
        string channelAccountId,
        ReadOnlyMemory<byte> rawBody,
        string signatureHeader,
        CancellationToken ct = default)
    {
        var creds = await ResolveCredentialsAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(creds.WebhookSecret))
        {
            throw new UnauthorizedAccessException("Vendure webhook secret is not configured for this store account.");
        }

        var secretBytes = Encoding.UTF8.GetBytes(creds.WebhookSecret);
        var expectedHex = Convert.ToHexStringLower(HMACSHA256.HashData(secretBytes, rawBody.Span));

        var providedBytes = Encoding.UTF8.GetBytes(signatureHeader.Trim().ToLowerInvariant());
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHex);

        if (providedBytes.Length != expectedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
        {
            throw new UnauthorizedAccessException("Invalid Vendure webhook HMAC signature.");
        }

        var dto = JsonSerializer.Deserialize(rawBody.Span, VendureJsonContext.Default.VendureOrderDto)
            ?? throw new InvalidOperationException("Failed to deserialize Vendure webhook order payload.");

        return VendureMapper.ToCanonicalOrder(tenantId, dto, Encoding.UTF8.GetString(rawBody.Span));
    }

    public async Task<OrderPollPage> PollOrdersSinceAsync(
        TenantId tenantId,
        string channelAccountId,
        SyncCursor cursor,
        CancellationToken ct = default)
    {
        var creds = await ResolveCredentialsAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);

        using var lease = await rateLimiter.AcquireAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            throw new InvalidOperationException("Per-tenant Vendure rate limit exceeded.");
        }

        var gql = new VendureGraphQlRequest(PollOrdersQuery, new Dictionary<string, object?> { ["updatedAfter"] = cursor.Value });
        using var response = await SendGraphQlAsync(creds, gql, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var parsed = await response.Content.ReadFromJsonAsync(VendureJsonContext.Default.VendureOrdersResponse, ct)
            .ConfigureAwait(false);

        var items = parsed?.Data?.Orders.Items ?? [];
        var canonical = items.Select(o => VendureMapper.ToCanonicalOrder(tenantId, o)).ToArray();
        var nextCursor = items.Count > 0 ? items[^1].UpdatedAt : cursor.Value;

        return new OrderPollPage(canonical, new SyncCursor(nextCursor));
    }

    public async Task<ChannelListingPage> FetchListingsPageAsync(
        TenantId tenantId,
        string channelAccountId,
        SyncCursor? cursor = null,
        CancellationToken ct = default)
    {
        const int pageSize = 50;
        var skip = cursor is not null && int.TryParse(cursor.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSkip) && parsedSkip >= 0
            ? parsedSkip
            : 0;

        var creds = await ResolveCredentialsAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);

        using var lease = await rateLimiter.AcquireAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            throw new InvalidOperationException("Per-tenant Vendure rate limit exceeded while syncing listings.");
        }

        var gql = new VendureGraphQlRequest(FetchVariantsQuery, new Dictionary<string, object?>
        {
            ["skip"] = skip,
            ["take"] = pageSize,
        });

        using var response = await SendGraphQlAsync(creds, gql, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var parsed = await response.Content.ReadFromJsonAsync(VendureJsonContext.Default.VendureCatalogVariantsResponse, ct)
            .ConfigureAwait(false);

        var variantList = parsed?.Data?.ProductVariants;
        var items = variantList?.Items ?? [];
        var listings = items
            .Where(v => !string.IsNullOrWhiteSpace(v.Sku))
            .Select(v => new CanonicalChannelListing(
                ExternalListingId: v.Id,
                ExternalSku: v.Sku.Trim(),
                Title: v.Name.Trim(),
                Price: v.PriceWithTax / 100m,
                Currency: v.CurrencyCode.ToUpperInvariant(),
                ChannelStock: v.StockOnHand))
            .ToArray();

        var nextSkip = skip + items.Count;
        var nextCursor = items.Count > 0 && variantList is not null && nextSkip < variantList.TotalItems
            ? new SyncCursor(nextSkip.ToString(CultureInfo.InvariantCulture))
            : null;

        return new ChannelListingPage(listings, nextCursor);
    }

    public Task<ListingSyncOutcome> PushStockAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        long availableQty,
        CancellationToken ct = default) =>
        ExecuteGraphQlMutationAsync(
            tenantId,
            channelAccountId,
            new VendureGraphQlRequest(UpdateStockMutation, new Dictionary<string, object?>
            {
                ["id"] = externalListingId,
                ["stockOnHand"] = (int)Math.Clamp(availableQty, 0, int.MaxValue),
            }),
            ct);

    public Task<ListingSyncOutcome> PushPriceAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalListingId,
        decimal price,
        string currency,
        CancellationToken ct = default) =>
        ExecuteGraphQlMutationAsync(
            tenantId,
            channelAccountId,
            new VendureGraphQlRequest(UpdatePriceMutation, new Dictionary<string, object?>
            {
                ["id"] = externalListingId,
                ["price"] = (int)Math.Round(price * 100m, 0, MidpointRounding.AwayFromZero),
            }),
            ct);

    public Task<ListingSyncOutcome> PushTrackingAsync(
        TenantId tenantId,
        string channelAccountId,
        string externalOrderId,
        string carrierCode,
        string trackingNumber,
        CancellationToken ct = default) =>
        ExecuteGraphQlMutationAsync(
            tenantId,
            channelAccountId,
            new VendureGraphQlRequest(PushTrackingMutation, new Dictionary<string, object?>
            {
                ["orderCode"] = externalOrderId,
                ["carrier"] = carrierCode,
                ["trackingCode"] = trackingNumber,
            }),
            ct);

    private async Task<ListingSyncOutcome> ExecuteGraphQlMutationAsync(
        TenantId tenantId,
        string channelAccountId,
        VendureGraphQlRequest request,
        CancellationToken ct)
    {
        var creds = await ResolveCredentialsAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);

        using var lease = await rateLimiter.AcquireAsync(tenantId, channelAccountId, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter);
            return new ListingSyncOutcome.RetryableFailure(retryAfter, "Local per-tenant Vendure rate limit reached.");
        }

        using var response = await SendGraphQlAsync(creds, request, ct).ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            return new ListingSyncOutcome.RetryableFailure(
                response.Headers.RetryAfter?.Delta,
                $"Vendure returned {(int)response.StatusCode}.");
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.Unauthorized,
                "Vendure Admin API credentials rejected.");
        }

        if (!response.IsSuccessStatusCode)
        {
            return new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.ValidationFailed,
                $"Vendure returned HTTP {(int)response.StatusCode}.");
        }

        var body = await response.Content.ReadFromJsonAsync(VendureJsonContext.Default.VendureMutationResponse, ct)
            .ConfigureAwait(false);

        if (body?.Errors is { Count: > 0 })
        {
            if (body.Errors.Any(e => string.Equals(e.Extensions?.Code, "ENTITY_NOT_FOUND", StringComparison.OrdinalIgnoreCase)))
            {
                // APOSD Ch. 10: Variant archived/deleted in Vendure -> clean AlreadyEnded outcome.
                return new ListingSyncOutcome.AlreadyEnded();
            }

            return new ListingSyncOutcome.RejectedPermanent(
                ConnectorErrorCode.ValidationFailed,
                body.Errors[0].Message);
        }

        return new ListingSyncOutcome.Updated();
    }

    private async Task<HttpResponseMessage> SendGraphQlAsync(
        VendureAccountCredentials creds,
        VendureGraphQlRequest payload,
        CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(VendureConnectorRegistration.ReadClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, creds.AdminApiUri)
        {
            Content = JsonContent.Create(payload, VendureJsonContext.Default.VendureGraphQlRequest),
        };
        request.Options.Set(VendureAuthHandler.AccountCredentialsKey, creds);
        return await client.SendAsync(request, ct).ConfigureAwait(false);
    }

    private async ValueTask<VendureAccountCredentials> ResolveCredentialsAsync(
        TenantId tenantId,
        string channelAccountId,
        CancellationToken ct)
    {
        if (configResolver is not null)
        {
            var account = await configResolver.GetRequiredConfigAsync(tenantId, ChannelId, channelAccountId, ct).ConfigureAwait(false);
            var validatedUri = OutboundUrlValidator.ValidateAndParse(account.BaseUrl.ToString(), options.Value.AllowLocalEndpoints);
            var username = account.Settings?.GetValueOrDefault("adminUsername") ?? string.Empty;
            var password = account.Secrets?.GetValueOrDefault("adminPassword") ?? account.AccessToken;
            var webhookSecret = account.WebhookSecret;

            return new VendureAccountCredentials(tenantId, channelAccountId, validatedUri, username, password, webhookSecret);
        }

        // Single-store fallback for local demos and unit tests without an account store.
        var opts = options.Value;
        var fallbackUri = OutboundUrlValidator.ValidateAndParse(opts.AdminApiUrl, opts.AllowLocalEndpoints);
        return new VendureAccountCredentials(
            tenantId,
            channelAccountId,
            fallbackUri,
            opts.AdminUsername,
            opts.AdminPassword,
            opts.WebhookSecret);
    }
}
