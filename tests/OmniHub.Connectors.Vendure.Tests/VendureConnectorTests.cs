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
