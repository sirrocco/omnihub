using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Connectors.Vendure.Tests;

public sealed class VendureConnectorTests
{
    private const string WebhookSecret = "vendure-test-secret";

    [Fact]
    public async Task Vendure_Webhook_And_GraphQl_Poller_Produce_Identical_Canonical_Order_With_Cents_Conversion()
    {
        const string orderDtoJson =
            """{"code":"VND-7788","currencyCode":"eur","updatedAt":"2026-06-01T12:00:00Z","lines":[{"quantity":2,"unitPriceWithTax":1999,"productVariant":{"sku":"MUG-RED"}}]}""";
        var pollResponseJson = "{\"data\":{\"orders\":{\"items\":[" + orderDtoJson + "]}}}";

        await using var provider = BuildProvider(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(pollResponseJson, Encoding.UTF8, "application/json"),
        });

        var orderProvider = provider.GetRequiredService<IOrderProvider>();
        var tenantId = TenantId.New();

        var bodyBytes = Encoding.UTF8.GetBytes(orderDtoJson);
        var validSig = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), bodyBytes));

        var fromWebhook = await orderProvider.ParseWebhookAsync(tenantId, "vendure-main", bodyBytes, validSig);
        var page = await orderProvider.PollOrdersSinceAsync(tenantId, "vendure-main", new SyncCursor("2026-06-01T10:00:00Z"));

        var fromPoller = Assert.Single(page.Orders);
        Assert.Equal("2026-06-01T12:00:00Z", page.NextCursor.Value);
        Assert.Equal(fromWebhook.IdempotencyKey, fromPoller.IdempotencyKey);
        Assert.Equal("VND-7788", fromPoller.ExternalOrderId);

        var line = Assert.Single(fromPoller.Lines);
        Assert.Equal("MUG-RED", line.ExternalSku);
        Assert.Equal(19.99m, line.UnitPrice);
        Assert.Equal("EUR", line.Currency);
    }

    [Fact]
    public async Task Vendure_Mutations_Handle_Stock_Price_Tracking_And_EntityNotFound_As_AlreadyEnded()
    {
        var requests = new List<string>();
        var returnNotFound = false;

        await using var provider = BuildProvider(req =>
        {
            requests.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var json = returnNotFound
                ? """{"errors":[{"message":"Variant not found","extensions":{"code":"ENTITY_NOT_FOUND"}}]}"""
                : """{"data":{"ok":true}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        var publisher = provider.GetRequiredService<IListingPublisher>();
        var tenantId = TenantId.New();

        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantId, "acc-1", "var-42", 18));
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushPriceAsync(tenantId, "acc-1", "var-42", 24.50m, "EUR"));
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushTrackingAsync(tenantId, "acc-1", "VND-7788", "inpost", "INP-12345"));

        Assert.Contains("\"stockOnHand\":18", requests[0], StringComparison.Ordinal);
        Assert.Contains("\"price\":2450", requests[1], StringComparison.Ordinal);
        Assert.Contains("\"trackingCode\":\"INP-12345\"", requests[2], StringComparison.Ordinal);

        returnNotFound = true;
        Assert.IsType<ListingSyncOutcome.AlreadyEnded>(await publisher.PushStockAsync(tenantId, "acc-1", "var-deleted", 0));
    }

    [Fact]
    public async Task Vendure_AuthHandler_Logs_In_Caches_Bearer_Token_And_Refreshes_On_401()
    {
        var loginCalls = 0;
        var seenAuthHeaders = new List<string?>();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Vendure:AdminApiUrl"] = "https://vendure.test/admin-api",
                ["Connectors:Vendure:AdminUsername"] = "superadmin",
                ["Connectors:Vendure:AdminPassword"] = "superadmin_dev",
                ["Connectors:Vendure:WebhookSecret"] = WebhookSecret,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddVendureConnector(config, () => new StubHttpMessageHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("mutation Login", StringComparison.Ordinal))
            {
                loginCalls++;
                var loginResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"login":{"id":"1","identifier":"superadmin"}}}""", Encoding.UTF8, "application/json"),
                };
                loginResp.Headers.Add("vendure-auth-token", $"tok-{loginCalls}");
                return loginResp;
            }

            var auth = req.Headers.Authorization?.ToString();
            seenAuthHeaders.Add(auth);

            // Simulate expired token on the 2nd business call
            if (seenAuthHeaders.Count == 2 && auth == "Bearer tok-1")
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"ok":true}}""", Encoding.UTF8, "application/json"),
            };
        }));

        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IListingPublisher>();
        var tenantId = TenantId.New();

        // Call 1: logs in once (tok-1) and succeeds
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantId, "acc-1", "v-1", 10));
        // Call 2: gets 401 with tok-1, refreshes to tok-2, and succeeds
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantId, "acc-1", "v-2", 5));

        Assert.Equal(2, loginCalls);
        Assert.Equal(["Bearer tok-1", "Bearer tok-1", "Bearer tok-2"], seenAuthHeaders);
    }

    [Fact]
    public async Task Vendure_ListingCatalogProvider_Fetches_Variants_With_Cents_Conversion_And_Pagination()
    {
        const string variantsJson =
            """
            {
              "data": {
                "productVariants": {
                  "totalItems": 3,
                  "items": [
                    { "id": "var-10", "sku": "MUG-RED", "name": "Red Mug", "priceWithTax": 1999, "currencyCode": "eur", "stockOnHand": 14 }
                  ]
                }
              }
            }
            """;

        await using var provider = BuildProvider(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(variantsJson, Encoding.UTF8, "application/json"),
        });

        var catalogProvider = provider.GetRequiredService<IListingCatalogProvider>();
        var page = await catalogProvider.FetchListingsPageAsync(TenantId.New(), "vendure-main");

        var item = Assert.Single(page.Listings);
        Assert.Equal("var-10", item.ExternalListingId);
        Assert.Equal("MUG-RED", item.ExternalSku);
        Assert.Equal("Red Mug", item.Title);
        Assert.Equal(19.99m, item.Price);
        Assert.Equal("EUR", item.Currency);
        Assert.Equal(14, item.ChannelStock);
        Assert.Equal("1", page.NextCursor?.Value);
    }

    [Fact]
    public async Task Vendure_Resolves_Isolated_PerTenant_Hosts_Credentials_And_WebhookSecrets_When_ConfigResolver_Registered()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        var accountA = new ChannelAccountConfig(
            tenantA, "vendure", "store-a",
            new Uri("https://store-a.vendure.test/admin-api"),
            AccessToken: string.Empty,
            WebhookSecret: "secret-a",
            Settings: new Dictionary<string, string> { ["adminUsername"] = "adminA" },
            Secrets: new Dictionary<string, string> { ["adminPassword"] = "passA" });

        var accountB = new ChannelAccountConfig(
            tenantB, "vendure", "store-b",
            new Uri("https://store-b.vendure.test/admin-api"),
            AccessToken: string.Empty,
            WebhookSecret: "secret-b",
            Settings: new Dictionary<string, string> { ["adminUsername"] = "adminB" },
            Secrets: new Dictionary<string, string> { ["adminPassword"] = "passB" });

        var seenHosts = new List<string>();
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IChannelAccountConfigResolver>(new InMemoryConfigResolver([accountA, accountB]));
        services.AddVendureConnector(config, () => new StubHttpMessageHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("mutation Login", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"login":{"id":"1","identifier":"admin"}}}""", Encoding.UTF8, "application/json"),
                };
                resp.Headers.Add("vendure-auth-token", $"tok-{req.RequestUri!.Host}");
                return resp;
            }

            seenHosts.Add($"{req.RequestUri!.Host}|{req.Headers.Authorization}");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"ok":true}}""", Encoding.UTF8, "application/json"),
            };
        }));

        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IListingPublisher>();
        var orderProvider = provider.GetRequiredService<IOrderProvider>();

        Assert.Equal("X-Vendure-Signature", orderProvider.WebhookSignatureHeaderName);
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantA, "store-a", "v-1", 10));
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantB, "store-b", "v-2", 20));

        Assert.Equal(
            ["store-a.vendure.test|Bearer tok-store-a.vendure.test", "store-b.vendure.test|Bearer tok-store-b.vendure.test"],
            seenHosts);

        const string orderDtoJson =
            """{"code":"VND-99","currencyCode":"eur","updatedAt":"2026-06-01T12:00:00Z","lines":[{"quantity":1,"unitPriceWithTax":500,"productVariant":{"sku":"SKU-1"}}]}""";
        var bodyBytes = Encoding.UTF8.GetBytes(orderDtoJson);
        var sigA = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret-a"), bodyBytes));

        var parsed = await orderProvider.ParseWebhookAsync(tenantA, "store-a", bodyBytes, sigA);
        Assert.Equal("VND-99", parsed.ExternalOrderId);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            orderProvider.ParseWebhookAsync(tenantB, "store-b", bodyBytes, sigA));
    }

    private sealed class InMemoryConfigResolver(IReadOnlyList<ChannelAccountConfig> accounts) : IChannelAccountConfigResolver
    {
        public ValueTask<ChannelAccountConfig> GetRequiredConfigAsync(
            TenantId tenantId, string channelId, string channelAccountId, CancellationToken ct = default) =>
            ValueTask.FromResult(accounts.Single(a =>
                a.TenantId == tenantId && a.ChannelId == channelId && a.ChannelAccountId == channelAccountId));
    }

    private static ServiceProvider BuildProvider(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Vendure:AdminApiUrl"] = "https://vendure.test/admin-api",
                ["Connectors:Vendure:WebhookSecret"] = WebhookSecret,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddVendureConnector(config, () => new StubHttpMessageHandler(responder));
        return services.BuildServiceProvider();
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
