using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Connectors.Shopify.Tests;

public sealed class ShopifyGoldenFixtureAndCanaryTests
{
    [Fact]
    public async Task GoldenFixture_RomanianCodOrder_WithDiacritics_MapsCleanly()
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "shopify_ro_cod_order.json");
        var rawBytes = await File.ReadAllBytesAsync(fixturePath);

        var tenantId = TenantId.New();
        const string webhookSecret = "shpss_golden_fixture_secret";
        var shop = new ChannelAccountConfig(
            tenantId,
            "shopify",
            "ro-main",
            new Uri("https://golden-ro.myshopify.com"),
            "shpat_golden_token",
            webhookSecret);

        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IChannelAccountConfigResolver>(new SingleShopResolver(shop));
        services.AddShopifyConnector(config, () => new NoOpHandler());
        await using var sp = services.BuildServiceProvider();

        var provider = sp.GetRequiredService<IOrderProvider>();
        var sig = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(webhookSecret), rawBytes));

        var canonical = await provider.ParseWebhookAsync(tenantId, "ro-main", rawBytes, sig, "orders/create");

        Assert.Equal("6123456789012", canonical.ExternalOrderId);
        Assert.Equal("#RO-2048", canonical.ExternalOrderNumber);
        Assert.Equal("RON", canonical.Currency);
        Assert.Equal(289.50m, canonical.TotalAmount);
        Assert.True(canonical.IsCashOnDelivery);
        Assert.Equal("Ștefan Popescu", canonical.CustomerName);
        Assert.Equal("Brașov", canonical.ShippingAddress?.City);
        Assert.Equal("Str. Ștefan cel Mare nr. 14", canonical.ShippingAddress?.Address1);
        Assert.Equal(2, canonical.Lines.Count);
        Assert.Equal("CAFEA-BOABE-1KG", canonical.Lines[0].ExternalSku);
        Assert.Equal(2, canonical.Lines[0].Quantity);
    }

    [Fact]
    public async Task ShopifyConnector_HttpPipeline_Automatically_Meters_Deprecation_And_Sunset_Headers()
    {
        var observedHeaders = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == ConnectorTelemetry.MeterName &&
                instrument.Name == "omnihub.connector.deprecation_warnings")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? channel = null;
            string? header = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "channel") channel = tag.Value?.ToString();
                if (tag.Key == "header") header = tag.Value?.ToString();
            }

            if (channel == "shopify" && header is not null)
            {
                observedHeaders.Add(header);
            }
        });
        listener.Start();

        var tenantId = TenantId.New();
        var shop = new ChannelAccountConfig(
            tenantId,
            "shopify",
            "dep-test",
            new Uri("https://dep-test.myshopify.com"),
            "shpat_dep_token",
            "shpss_dep_secret");

        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IChannelAccountConfigResolver>(new SingleShopResolver(shop));
        services.AddShopifyConnector(config, () => new DeprecationHeaderStubHandler());
        await using var sp = services.BuildServiceProvider();

        var provider = sp.GetRequiredService<IOrderProvider>();
        await provider.PollOrdersSinceAsync(tenantId, "dep-test", new SyncCursor("2026-12-01T00:00:00Z"));

        Assert.Contains("X-Shopify-API-Deprecated-Reason", observedHeaders);
        Assert.Contains("Sunset", observedHeaders);
    }

    [Fact]
    [Trait("Category", "LiveSandbox")]
    public async Task LiveSandbox_Canary_PollsOrdersAndListings_WhenCredentialsConfigured()
    {
        var storeUrl = Environment.GetEnvironmentVariable("OMNIHUB_SANDBOX_SHOPIFY_URL");
        var accessToken = Environment.GetEnvironmentVariable("OMNIHUB_SANDBOX_SHOPIFY_TOKEN");
        if (string.IsNullOrWhiteSpace(storeUrl) || string.IsNullOrWhiteSpace(accessToken))
        {
            // Skips cleanly locally; executed nightly in CI when sandbox secrets are configured.
            return;
        }

        var tenantId = TenantId.New();
        var shop = new ChannelAccountConfig(
            tenantId,
            "shopify",
            "sandbox-canary",
            new Uri(storeUrl),
            accessToken,
            "unused-for-polling");

        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IChannelAccountConfigResolver>(new SingleShopResolver(shop));
        services.AddShopifyConnector(config);
        await using var sp = services.BuildServiceProvider();

        var orderProvider = sp.GetRequiredService<IOrderProvider>();
        var listingProvider = sp.GetRequiredService<IListingCatalogProvider>();

        var ordersPage = await orderProvider.PollOrdersSinceAsync(
            tenantId, "sandbox-canary", new SyncCursor(DateTimeOffset.UtcNow.AddDays(-7).ToString("O")));
        Assert.NotNull(ordersPage.NextCursor);

        var listingsPage = await listingProvider.FetchListingsPageAsync(tenantId, "sandbox-canary");
        Assert.NotNull(listingsPage.Listings);
    }

    private sealed class SingleShopResolver(ChannelAccountConfig account) : IChannelAccountConfigResolver
    {
        public ValueTask<ChannelAccountConfig> GetRequiredConfigAsync(
            TenantId tenantId,
            string channelId,
            string channelAccountId,
            CancellationToken ct = default) =>
            ValueTask.FromResult(account);
    }

    private sealed class NoOpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class DeprecationHeaderStubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"orders":[]}""", Encoding.UTF8, "application/json"),
            };
            resp.Headers.TryAddWithoutValidation("X-Shopify-API-Deprecated-Reason", "https://shopify.dev/changelog");
            resp.Headers.TryAddWithoutValidation("Sunset", "Wed, 01 Oct 2026 00:00:00 GMT");
            return Task.FromResult(resp);
        }
    }
}
