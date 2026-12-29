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
    [Fact]
    public async Task Multiple_Shopify_Shops_Across_Tenants_Use_Isolated_Hosts_Tokens_Locations_And_Secrets()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        var shopA1 = new ChannelAccountConfig(
            tenantA, "shopify", "shop-a-us",
            new Uri("https://acme-us.myshopify.com"),
            "shpat_acme_us_token", "shpss_acme_us_secret",
            new Dictionary<string, string> { ["locationId"] = "111" });

        var shopA2 = new ChannelAccountConfig(
            tenantA, "shopify", "shop-a-eu",
            new Uri("https://acme-eu.myshopify.com"),
            "shpat_acme_eu_token", "shpss_acme_eu_secret",
            new Dictionary<string, string> { ["locationId"] = "222" });

        var shopB = new ChannelAccountConfig(
            tenantB, "shopify", "shop-b-main",
            new Uri("https://beta-store.myshopify.com"),
            "shpat_beta_token", "shpss_beta_secret",
            new Dictionary<string, string> { ["locationId"] = "333" });

        // Secure by Design: ToString() must redact tokens and secrets
        var serialized = shopA1.ToString();
        Assert.DoesNotContain("shpat_acme_us_token", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("shpss_acme_us_secret", serialized, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", serialized, StringComparison.Ordinal);

        var captured = new List<(string Host, string Token, string Body)>();
        await using var provider = BuildProvider(
            [shopA1, shopA2, shopB],
            req =>
            {
                var token = req.Headers.GetValues("X-Shopify-Access-Token").Single();
                var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                captured.Add((req.RequestUri!.Host, token, body));
                return new HttpResponseMessage(HttpStatusCode.OK);
            });

        var publisher = provider.GetRequiredService<IListingPublisher>();
        var orderProvider = provider.GetRequiredService<IOrderProvider>();

        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantA, "shop-a-us", "9001", 10));
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantA, "shop-a-eu", "9002", 20));
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantB, "shop-b-main", "9003", 30));

        Assert.Equal(("acme-us.myshopify.com", "shpat_acme_us_token"), (captured[0].Host, captured[0].Token));
        Assert.Contains("\"location_id\":111", captured[0].Body, StringComparison.Ordinal);

        Assert.Equal(("acme-eu.myshopify.com", "shpat_acme_eu_token"), (captured[1].Host, captured[1].Token));
        Assert.Contains("\"location_id\":222", captured[1].Body, StringComparison.Ordinal);

        Assert.Equal(("beta-store.myshopify.com", "shpat_beta_token"), (captured[2].Host, captured[2].Token));
        Assert.Contains("\"location_id\":333", captured[2].Body, StringComparison.Ordinal);

        // Webhook signed with shopA1's secret is accepted for shopA1 but rejected for shopA2!
        const string orderJson =
            """{"id":5891002341,"name":"#1042","currency":"usd","updated_at":"2026-06-01T14:30:00Z","line_items":[{"sku":"MUG-RED-01","variant_id":99001,"quantity":2,"price":"19.99"}]}""";
        var bodyBytes = Encoding.UTF8.GetBytes(orderJson);
        var shopA1Sig = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(shopA1.WebhookSecret), bodyBytes));

        var parsed = await orderProvider.ParseWebhookAsync(tenantA, "shop-a-us", bodyBytes, shopA1Sig);
        Assert.Equal("5891002341", parsed.ExternalOrderId);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            orderProvider.ParseWebhookAsync(tenantA, "shop-a-eu", bodyBytes, shopA1Sig));
    }

    [Fact]
    public async Task Webhook_And_Cursor_Poller_Produce_Identical_Canonical_Order()
    {
        var tenantId = TenantId.New();
        var shop = new ChannelAccountConfig(
            tenantId, "shopify", "shop-main",
            new Uri("https://demo-shop.myshopify.com"),
            "shpat_demo", "shpss_demo");

        const string orderJson =
            """{"id":5891002341,"name":"#1042","currency":"usd","updated_at":"2026-06-01T14:30:00Z","line_items":[{"sku":"MUG-RED-01","variant_id":99001,"quantity":2,"price":"19.99"}]}""";
        var pollJson = "{\"orders\":[" + orderJson + "]}";

        await using var provider = BuildProvider(
            [shop],
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(pollJson, Encoding.UTF8, "application/json"),
            });

        var orderProvider = provider.GetRequiredService<IOrderProvider>();
        var bodyBytes = Encoding.UTF8.GetBytes(orderJson);
        var validSig = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(shop.WebhookSecret), bodyBytes));

        var fromWebhook = await orderProvider.ParseWebhookAsync(tenantId, "shop-main", bodyBytes, validSig);
        var polledPage = await orderProvider.PollOrdersSinceAsync(tenantId, "shop-main", new SyncCursor("2026-06-01T12:00:00Z"));

        var fromPoller = Assert.Single(polledPage.Orders);
        Assert.Equal("2026-06-01T14:30:00Z", polledPage.NextCursor.Value);
        Assert.Equal(fromWebhook.IdempotencyKey, fromPoller.IdempotencyKey);
        Assert.Equal(fromWebhook.Lines, fromPoller.Lines);
    }

    [Fact]
    public async Task ListingPublisher_Maps_404_429_PerTenant_RateLimits_And_ShadowPolicy()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        var shopA = new ChannelAccountConfig(
            tenantA, "shopify", "shop-a", new Uri("https://a.myshopify.com"), "tok-a", "sec-a",
            new Dictionary<string, string> { ["locationId"] = "1" });
        var shopB = new ChannelAccountConfig(
            tenantB, "shopify", "shop-b", new Uri("https://b.myshopify.com"), "tok-b", "sec-b",
            new Dictionary<string, string> { ["locationId"] = "2" });

        var httpCalls = 0;
        var nextStatus = HttpStatusCode.NotFound;

        await using var provider = BuildProvider(
            [shopA, shopB],
            _ =>
            {
                Interlocked.Increment(ref httpCalls);
                var resp = new HttpResponseMessage(nextStatus);
                if (nextStatus == HttpStatusCode.TooManyRequests)
                {
                    resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                }

                return resp;
            },
            rateLimitPermitLimit: 1);

        var publisher = provider.GetRequiredService<IListingPublisher>();

        // Tenant A gets 404 -> AlreadyEnded (exhausts its 1-token bucket)
        Assert.IsType<ListingSyncOutcome.AlreadyEnded>(await publisher.PushStockAsync(tenantA, "shop-a", "77001", 0));

        // Tenant A's immediate next call is locally throttled
        Assert.IsType<ListingSyncOutcome.RetryableFailure>(await publisher.PushStockAsync(tenantA, "shop-a", "77001", 5));

        // Tenant B is unaffected and succeeds
        nextStatus = HttpStatusCode.OK;
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushPriceAsync(tenantB, "shop-b", "88001", 29.95m, "USD"));
        Assert.Equal(2, httpCalls);

        // Wrapped in SDK Shadow Mode policy: zero additional HTTP calls
        var guarded = new ExecutionModeListingPublisher(publisher, new AlwaysShadowResolver());
        Assert.IsType<ListingSyncOutcome.ShadowIntercepted>(await guarded.PushTrackingAsync(tenantB, "shop-b", "5891", "InPost", "INP-1"));
        Assert.Equal(2, httpCalls);
    }

    [Fact]
    public async Task ListingCatalogProvider_Fetches_Shopify_Variants_Via_GraphQl_And_Prefers_OnHand_Over_Available()
    {
        var tenantId = TenantId.New();
        var shop = new ChannelAccountConfig(
            tenantId, "shopify", "shop-main",
            new Uri("https://demo-shop.myshopify.com"),
            "shpat_catalog", "shpss_catalog",
            new Dictionary<string, string> { ["currency"] = "EUR" });

        // Variant 1 has available=0 (last unit already ordered!) but true physical on_hand=1.
        const string graphqlJson =
            """
            {
              "data": {
                "productVariants": {
                  "nodes": [
                    {
                      "id": "gid://shopify/ProductVariant/91001",
                      "sku": "MUG-RED-01",
                      "displayName": "Ceramic Mug - Red",
                      "price": "19.99",
                      "inventoryQuantity": 0,
                      "inventoryItem": {
                        "id": "gid://shopify/InventoryItem/4900111",
                        "inventoryLevels": {
                          "nodes": [
                            { "quantities": [ { "name": "on_hand", "quantity": 1 } ] }
                          ]
                        }
                      }
                    },
                    {
                      "id": "gid://shopify/ProductVariant/91002",
                      "sku": "",
                      "displayName": "Ceramic Mug - Default Title",
                      "price": "24.50",
                      "inventoryQuantity": 5,
                      "inventoryItem": {
                        "id": "gid://shopify/InventoryItem/4900222",
                        "inventoryLevels": { "nodes": [] }
                      }
                    }
                  ],
                  "pageInfo": { "hasNextPage": false, "endCursor": null }
                }
              }
            }
            """;

        string? capturedBody = null;
        await using var provider = BuildProvider(
            [shop],
            req =>
            {
                capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(graphqlJson, Encoding.UTF8, "application/json"),
                };
            });

        var catalogProvider = provider.GetRequiredService<IListingCatalogProvider>();
        var page = await catalogProvider.FetchListingsPageAsync(tenantId, "shop-main", new SyncCursor("cursor-abc"));

        Assert.Contains("cursor-abc", capturedBody, StringComparison.Ordinal);
        Assert.Null(page.NextCursor);
        Assert.Equal(2, page.Listings.Count);

        var red = page.Listings[0];
        Assert.Equal("4900111", red.ExternalListingId);
        Assert.Equal("MUG-RED-01", red.ExternalSku);
        Assert.Equal("Ceramic Mug - Red", red.Title);
        Assert.Equal(19.99m, red.Price);
        Assert.Equal("EUR", red.Currency);
        Assert.Equal(1, red.ChannelStock); // on_hand (1) beats available (0)!
        Assert.Equal("91001", red.Metadata!["variantId"]);

        var fallback = page.Listings[1];
        Assert.Equal("SHOPIFY-VAR-91002", fallback.ExternalSku);
        Assert.Equal("Ceramic Mug", fallback.Title);
        Assert.Equal(5, fallback.ChannelStock);
    }

    [Fact]
    public async Task InventoryWebhook_Parses_In_PullFromChannel_Mode_And_Ignores_In_PushToChannel_Mode()
    {
        var tenantId = TenantId.New();
        const string secret = "whsec_shopify_inv_test";
        var pullShop = new ChannelAccountConfig(
            tenantId, "shopify", "pull-store",
            new Uri("https://pull.myshopify.com"),
            AccessToken: "shpat_1",
            WebhookSecret: secret,
            Settings: new Dictionary<string, string> { ["stockSyncMode"] = "PullFromChannel", ["locationId"] = "999" });

        var pushShop = new ChannelAccountConfig(
            tenantId, "shopify", "push-store",
            new Uri("https://push.myshopify.com"),
            AccessToken: "shpat_2",
            WebhookSecret: secret,
            Settings: new Dictionary<string, string> { ["stockSyncMode"] = "PushToChannel" });

        await using var provider = BuildProvider([pullShop, pushShop], _ => new HttpResponseMessage(HttpStatusCode.OK));
        var invWebhook = provider.GetRequiredService<IInventoryWebhookProvider>();

        Assert.True(invWebhook.CanHandleInventoryWebhook("inventory_levels/update"));
        Assert.False(invWebhook.CanHandleInventoryWebhook("orders/create"));

        var bodyBytes = Encoding.UTF8.GetBytes("""{"inventory_item_id":52468583956827,"location_id":999,"available":14,"updated_at":"2026-12-29T17:00:00Z"}""");
        var validSig = Convert.ToBase64String(
            System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), bodyBytes));

        // Invalid signature fails closed
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            invWebhook.ParseInventoryWebhookAsync(tenantId, "pull-store", bodyBytes, "invalid-sig", "inventory_levels/update"));

        // PushToChannel ignores inbound stock updates (zero echo loops)
        var ignored = await invWebhook.ParseInventoryWebhookAsync(tenantId, "push-store", bodyBytes, validSig, "inventory_levels/update");
        Assert.Null(ignored);

        // PullFromChannel parses canonical inventory event
        var parsed = await invWebhook.ParseInventoryWebhookAsync(tenantId, "pull-store", bodyBytes, validSig, "inventory_levels/update");
        Assert.NotNull(parsed);
        Assert.Equal("52468583956827", parsed.ExternalListingId);
        Assert.Equal(14, parsed.AvailableQty);
    }

    [Fact]
    public async Task SideEffect_Client_Initializes_Cleanly_Without_OptionsValidationException()
    {
        await using var provider = BuildProvider([], _ => new HttpResponseMessage(HttpStatusCode.OK));
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var sideEffectClient = factory.CreateClient("Shopify:SideEffect");
        using var readClient = factory.CreateClient("Shopify:Read");
        Assert.NotNull(sideEffectClient);
        Assert.NotNull(readClient);
    }

    [Fact]
    public async Task ClientCredentials_Exchanges_ClientId_And_Secret_Once_And_Caches_AccessToken()
    {
        var tenantId = TenantId.New();
        var shop = new ChannelAccountConfig(
            tenantId, "shopify", "dev-dashboard-shop",
            new Uri("https://zola-test.myshopify.com"),
            AccessToken: string.Empty,
            WebhookSecret: string.Empty,
            Settings: new Dictionary<string, string> { ["clientId"] = "cid_12345" },
            Secrets: new Dictionary<string, string> { ["clientSecret"] = "shpss_secret_999" });

        var tokenRequests = 0;
        var seenAccessTokens = new List<string>();

        await using var provider = BuildProvider(
            [shop],
            req =>
            {
                if (req.RequestUri!.AbsolutePath == "/admin/oauth/access_token")
                {
                    tokenRequests++;
                    var form = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    Assert.Contains("grant_type=client_credentials", form, StringComparison.Ordinal);
                    Assert.Contains("client_id=cid_12345", form, StringComparison.Ordinal);
                    Assert.Contains("client_secret=shpss_secret_999", form, StringComparison.Ordinal);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"access_token":"shpat_minted_24h","expires_in":86399}""", Encoding.UTF8, "application/json"),
                    };
                }

                seenAccessTokens.Add(req.Headers.GetValues("X-Shopify-Access-Token").Single());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"productVariants":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}""", Encoding.UTF8, "application/json"),
                };
            });

        var catalog = provider.GetRequiredService<IListingCatalogProvider>();
        await catalog.FetchListingsPageAsync(tenantId, "dev-dashboard-shop");
        await catalog.FetchListingsPageAsync(tenantId, "dev-dashboard-shop");

        Assert.Equal(1, tokenRequests);
        Assert.Equal(["shpat_minted_24h", "shpat_minted_24h"], seenAccessTokens);
    }

    [Fact]
    public async Task Webhook_Declares_Header_Metadata_And_Maps_Cancelled_Topic_Inside_Connector()
    {
        var tenantId = TenantId.New();
        var shop = new ChannelAccountConfig(
            tenantId, "shopify", "shop-main",
            new Uri("https://demo-shop.myshopify.com"),
            "shpat_demo", "shpss_demo");

        await using var provider = BuildProvider([shop], _ => new HttpResponseMessage(HttpStatusCode.OK));
        var orderProvider = provider.GetRequiredService<IOrderProvider>();

        Assert.Equal("X-Shopify-Hmac-Sha256", orderProvider.WebhookSignatureHeaderName);
        Assert.Equal("X-Shopify-Topic", orderProvider.WebhookTopicHeaderName);

        const string orderJson =
            """{"id":5891002342,"name":"#1043","currency":"usd","updated_at":"2026-06-01T14:30:00Z","line_items":[{"sku":"MUG-RED-01","variant_id":99001,"quantity":1,"price":"19.99"}]}""";
        var bodyBytes = Encoding.UTF8.GetBytes(orderJson);
        var validSig = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(shop.WebhookSecret), bodyBytes));

        var cancelled = await orderProvider.ParseWebhookAsync(tenantId, "shop-main", bodyBytes, validSig, "orders/cancelled");
        Assert.True(cancelled.IsCancelled);
    }

    private static ServiceProvider BuildProvider(
        IReadOnlyList<ChannelAccountConfig> accounts,
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        int rateLimitPermitLimit = 40)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Shopify:ApiVersion"] = "2026-01",
                ["Connectors:Shopify:RateLimitPermitLimit"] = rateLimitPermitLimit.ToString(CultureInfo.InvariantCulture),
                ["Connectors:Shopify:RateLimitTokensPerPeriod"] = "1",
                ["Connectors:Shopify:RateLimitReplenishmentSeconds"] = "60",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IChannelAccountConfigResolver>(new InMemoryAccountConfigResolver(accounts));
        services.AddShopifyConnector(config, () => new StubHttpMessageHandler(responder));
        return services.BuildServiceProvider();
    }

    private sealed class InMemoryAccountConfigResolver(IReadOnlyList<ChannelAccountConfig> accounts)
        : IChannelAccountConfigResolver
    {
        public ValueTask<ChannelAccountConfig> GetRequiredConfigAsync(
            TenantId tenantId,
            string channelId,
            string channelAccountId,
            CancellationToken ct = default)
        {
            var found = accounts.FirstOrDefault(a =>
                a.TenantId == tenantId &&
                string.Equals(a.ChannelId, channelId, StringComparison.Ordinal) &&
                string.Equals(a.ChannelAccountId, channelAccountId, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"Channel account '{channelAccountId}' not found for tenant '{tenantId}'.");

            return ValueTask.FromResult(found);
        }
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
