using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Connectors.Shopify.Tests;

public sealed class ShopifyConnectorTests
{
    private const string WebhookSecret = "shpss_test_webhook_secret_123";
    private const string AccessToken = "shpat_test_access_token_456";

    [Fact]
    public async Task Webhook_Base64_Hmac_And_Cursor_Poller_Produce_Identical_Canonical_Order()
    {
        const string orderJson =
            """{"id":5891002341,"name":"#1042","currency":"usd","updated_at":"2026-06-01T14:30:00Z","line_items":[{"sku":"MUG-RED-01","variant_id":99001,"quantity":2,"price":"19.99"}]}""";
        var pollJson = "{\"orders\":[" + orderJson + "]}";

        string? seenTokenHeader = null;
        await using var provider = BuildProvider(req =>
        {
            seenTokenHeader = req.Headers.TryGetValues("X-Shopify-Access-Token", out var vals)
                ? vals.FirstOrDefault()
                : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(pollJson, Encoding.UTF8, "application/json"),
            };
        });

        var orderProvider = provider.GetRequiredService<IOrderProvider>();
        var tenantId = TenantId.New();

        var bodyBytes = Encoding.UTF8.GetBytes(orderJson);
        var validBase64Hmac = Convert.ToBase64String(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), bodyBytes));

        var fromWebhook = await orderProvider.ParseWebhookAsync(tenantId, "shop-main", bodyBytes, validBase64Hmac);
        var polledPage = await orderProvider.PollOrdersSinceAsync(tenantId, "shop-main", new SyncCursor("2026-06-01T12:00:00Z"));

        Assert.Equal(AccessToken, seenTokenHeader);
        var fromPoller = Assert.Single(polledPage.Orders);
        Assert.Equal("2026-06-01T14:30:00Z", polledPage.NextCursor.Value);
        Assert.Equal(fromWebhook.IdempotencyKey, fromPoller.IdempotencyKey);
        Assert.Equal("5891002341", fromPoller.ExternalOrderId);

        var line = Assert.Single(fromPoller.Lines);
        Assert.Equal("MUG-RED-01", line.ExternalSku);
        Assert.Equal(2, line.Quantity);
        Assert.Equal(19.99m, line.UnitPrice);
        Assert.Equal("USD", line.Currency);

        // Invalid signature & malformed base64 must be rejected
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            orderProvider.ParseWebhookAsync(tenantId, "shop-main", bodyBytes, Convert.ToBase64String(new byte[32])));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            orderProvider.ParseWebhookAsync(tenantId, "shop-main", bodyBytes, "not-base64!!!"));
    }

    [Fact]
    public async Task ListingPublisher_Sends_Stock_Price_Tracking_And_Maps_404_And_429_Cleanly()
    {
        var captured = new List<(HttpMethod Method, string Path, string Body)>();
        var nextStatus = HttpStatusCode.OK;

        await using var provider = BuildProvider(req =>
        {
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            captured.Add((req.Method, req.RequestUri!.AbsolutePath, body));

            var resp = new HttpResponseMessage(nextStatus);
            if (nextStatus == HttpStatusCode.TooManyRequests)
            {
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(4));
            }

            return resp;
        });

        var publisher = provider.GetRequiredService<IListingPublisher>();
        var tenantId = TenantId.New();

        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantId, "shop-1", "77001", 15));
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushPriceAsync(tenantId, "shop-1", "88001", 29.95m, "USD"));
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushTrackingAsync(tenantId, "shop-1", "5891002341", "InPost", "INP-555"));

        Assert.Contains("/inventory_levels/set.json", captured[0].Path, StringComparison.Ordinal);
        Assert.Contains("\"inventory_item_id\":77001", captured[0].Body, StringComparison.Ordinal);
        Assert.Contains("\"available\":15", captured[0].Body, StringComparison.Ordinal);

        Assert.Contains("/variants/88001.json", captured[1].Path, StringComparison.Ordinal);
        Assert.Contains("\"price\":\"29.95\"", captured[1].Body, StringComparison.Ordinal);

        Assert.Contains("/orders/5891002341/fulfillments.json", captured[2].Path, StringComparison.Ordinal);
        Assert.Contains("\"number\":\"INP-555\"", captured[2].Body, StringComparison.Ordinal);

        // 404 -> AlreadyEnded (APOSD Ch. 10)
        nextStatus = HttpStatusCode.NotFound;
        Assert.IsType<ListingSyncOutcome.AlreadyEnded>(await publisher.PushStockAsync(tenantId, "shop-1", "77001", 0));

        // 429 -> RetryableFailure with RetryAfter
        nextStatus = HttpStatusCode.TooManyRequests;
        var throttled = Assert.IsType<ListingSyncOutcome.RetryableFailure>(
            await publisher.PushStockAsync(tenantId, "shop-1", "77001", 0));
        Assert.Equal(TimeSpan.FromSeconds(4), throttled.RetryAfter);

        // Non-numeric inventory item ID -> RejectedPermanent without sending HTTP
        var countBefore = captured.Count;
        Assert.IsType<ListingSyncOutcome.RejectedPermanent>(
            await publisher.PushStockAsync(tenantId, "shop-1", "not-a-number", 5));
        Assert.Equal(countBefore, captured.Count);
    }

    [Fact]
    public async Task PerTenant_RateLimiter_Isolates_Tenants_And_ShadowPolicy_Blocks_Http()
    {
        var httpCalls = 0;
        await using var provider = BuildProvider(
            _ =>
            {
                Interlocked.Increment(ref httpCalls);
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
            rateLimitPermitLimit: 1);

        var innerPublisher = provider.GetRequiredService<IListingPublisher>();
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        // Tenant A exhausts its 1-token bucket
        Assert.IsType<ListingSyncOutcome.Updated>(await innerPublisher.PushStockAsync(tenantA, "shop-a", "101", 5));
        Assert.IsType<ListingSyncOutcome.RetryableFailure>(await innerPublisher.PushStockAsync(tenantA, "shop-a", "101", 4));

        // Tenant B is unaffected
        Assert.IsType<ListingSyncOutcome.Updated>(await innerPublisher.PushStockAsync(tenantB, "shop-b", "202", 9));
        Assert.Equal(2, httpCalls);

        // Wrapped in SDK Shadow Mode policy: zero additional HTTP calls
        var guarded = new ExecutionModeListingPublisher(innerPublisher, new AlwaysShadowResolver());
        Assert.IsType<ListingSyncOutcome.ShadowIntercepted>(await guarded.PushStockAsync(tenantB, "shop-b", "202", 8));
        Assert.Equal(2, httpCalls);
    }

    private static ServiceProvider BuildProvider(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        int rateLimitPermitLimit = 40)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Shopify:ShopBaseUrl"] = "https://demo-shop.myshopify.com",
                ["Connectors:Shopify:ApiVersion"] = "2026-01",
                ["Connectors:Shopify:AccessToken"] = AccessToken,
                ["Connectors:Shopify:WebhookSecret"] = WebhookSecret,
                ["Connectors:Shopify:DefaultLocationId"] = "12345",
                ["Connectors:Shopify:RateLimitPermitLimit"] = rateLimitPermitLimit.ToString(CultureInfo.InvariantCulture),
                ["Connectors:Shopify:RateLimitTokensPerPeriod"] = "1",
                ["Connectors:Shopify:RateLimitReplenishmentSeconds"] = "60",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddShopifyConnector(config, () => new StubHttpMessageHandler(responder));
        return services.BuildServiceProvider();
    }

    private sealed class AlwaysShadowResolver : ITenantExecutionModeResolver
    {
        public ValueTask<TenantExecutionMode> GetExecutionModeAsync(TenantId tenantId, CancellationToken ct = default) =>
            ValueTask.FromResult(TenantExecutionMode.Shadow);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
