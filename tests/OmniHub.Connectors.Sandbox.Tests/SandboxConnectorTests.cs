using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OmniHub.Connectors.Sdk;
using OmniHub.ConnectorWorker;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Connectors.Sandbox.Tests;

public sealed class SandboxConnectorTests
{
    private const string WebhookSecret = "test-secret-123";

    [Fact]
    public async Task Courier_PartialFailure_Contracts_Map_400_429_And_Timeout_With_Zero_Duplicate_Posts()
    {
        var postAttempts = 0;
        HttpResponseMessage? nextResponse = null;
        Exception? nextException = null;

        await using var provider = BuildProvider(
            req =>
            {
                if (req.Method == HttpMethod.Post)
                {
                    Interlocked.Increment(ref postAttempts);
                }

                if (nextException is not null)
                {
                    throw nextException;
                }

                return nextResponse!;
            });

        var gateway = provider.GetRequiredService<ICarrierGateway>();
        var shipment = new CanonicalShipmentRequest(
            TenantId.New(), "acc-1", Guid.CreateVersion7(), "Jane Doe", "Main 1", "00-001", "Warsaw", "PL", 1.2m);

        // 1. 400 -> RejectedPermanent
        nextResponse = new HttpResponseMessage(HttpStatusCode.BadRequest);
        var rejected = await gateway.CreateLabelAsync(shipment, "key-400");
        Assert.IsType<LabelCreationOutcome.RejectedPermanent>(rejected);
        Assert.Equal(1, postAttempts);

        // 2. 429 with Retry-After -> RetryableFailure
        var rateLimitedResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        rateLimitedResp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
        nextResponse = rateLimitedResp;
        var retryable = await gateway.CreateLabelAsync(shipment, "key-429");
        var retryableTyped = Assert.IsType<LabelCreationOutcome.RetryableFailure>(retryable);
        Assert.Equal(TimeSpan.FromSeconds(12), retryableTyped.RetryAfter);
        Assert.Equal(2, postAttempts);

        // 3. Simulated socket timeout -> UncertainTimeout with ZERO automatic retries
        nextResponse = null;
        nextException = new TaskCanceledException("Simulated socket timeout");
        var uncertain = await gateway.CreateLabelAsync(shipment, "key-timeout");
        var uncertainTyped = Assert.IsType<LabelCreationOutcome.UncertainTimeout>(uncertain);
        Assert.Equal("key-timeout", uncertainTyped.IdempotencyKey);
        Assert.Equal(3, postAttempts); // Exactly 1 POST for the timeout call — never auto-retried!

        // 4. ReconcileLabelAsync finds the label created before timeout
        nextException = null;
        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4-FAKE");
        nextResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{"trackingNumber":"TRK-999","labelBase64":"{{Convert.ToBase64String(pdfBytes)}}","format":"PDF","carrierReference":"REF-999"}""",
                Encoding.UTF8,
                "application/json"),
        };

        var reconciled = await gateway.ReconcileLabelAsync(shipment.TenantId, "acc-1", "key-timeout");
        var found = Assert.IsType<LabelReconciliationOutcome.Found>(reconciled);
        Assert.Equal("TRK-999", found.Label.TrackingNumber);
        Assert.Equal(pdfBytes, found.Label.LabelPayload);
    }

    [Fact]
    public async Task Marketplace_Webhook_And_Poller_Produce_Identical_Canonical_Order_And_IdempotencyKey()
    {
        const string orderJson = """{"orderId":"SBX-500","items":[{"offerSku":"SKU-1","qty":2,"unitPrice":19.50,"currency":"USD"}]}""";
        const string pollJson = $$"""{"orders":[{{orderJson}}],"nextCursor":"cursor-2"}""";

        await using var provider = BuildProvider(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(pollJson, Encoding.UTF8, "application/json"),
        });

        var orderProvider = provider.GetRequiredService<IOrderProvider>();
        var tenantId = TenantId.New();

        var bodyBytes = Encoding.UTF8.GetBytes(orderJson);
        var validSig = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), bodyBytes));

        var fromWebhook = await orderProvider.ParseWebhookAsync(tenantId, "acc-1", bodyBytes, validSig);
        var polledPage = await orderProvider.PollOrdersSinceAsync(tenantId, "acc-1", new SyncCursor("cursor-1"));

        var fromPoller = Assert.Single(polledPage.Orders);
        Assert.Equal("cursor-2", polledPage.NextCursor.Value);
        Assert.Equal(fromWebhook.IdempotencyKey, fromPoller.IdempotencyKey);
        Assert.Equal(fromWebhook.ExternalOrderId, fromPoller.ExternalOrderId);
        Assert.Equal(fromWebhook.Lines, fromPoller.Lines);

        // Invalid signature must be rejected
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            orderProvider.ParseWebhookAsync(tenantId, "acc-1", bodyBytes, "bad-signature"));
    }

    [Fact]
    public async Task ListingPublisher_Maps_410_Gone_To_AlreadyEnded_And_Isolates_PerTenant_RateLimits()
    {
        await using var provider = BuildProvider(
            req =>
            {
                if (req.RequestUri!.AbsolutePath.Contains("ENDED", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.Gone);
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            },
            rateLimitPermitLimit: 1);

        var publisher = provider.GetRequiredService<IListingPublisher>();
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        // Tenant A consumes its 1 token (410 Gone -> AlreadyEnded)
        var ended = await publisher.PushStockAsync(tenantA, "acc-a", "ENDED-1", 0);
        Assert.IsType<ListingSyncOutcome.AlreadyEnded>(ended);

        // Tenant A's immediate second request is rate-limited locally
        var throttledA = await publisher.PushStockAsync(tenantA, "acc-a", "ACTIVE-1", 5);
        Assert.IsType<ListingSyncOutcome.RetryableFailure>(throttledA);

        // Tenant B is completely unaffected by Tenant A exhausting its bucket
        var okB = await publisher.PushStockAsync(tenantB, "acc-b", "ACTIVE-2", 10);
        Assert.IsType<ListingSyncOutcome.Updated>(okB);
    }

    [Fact]
    public async Task StockSyncCoalescer_Collapses_FlashSale_Burst_Into_Single_Latest_Version_Push()
    {
        var pushedBodies = new List<string>();
        await using var provider = BuildProvider(req =>
        {
            pushedBodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var publisher = provider.GetRequiredService<IListingPublisher>();
        var coalescer = new StockSyncCoalescer();
        var tenantId = TenantId.New();

        // Simulate 10 rapid stock changes arriving out-of-order (stale version 3 after version 10)
        for (var v = 1; v <= 10; v++)
        {
            coalescer.Enqueue(tenantId, "acc-1", "LISTING-HOT", availableQty: 100 - v, version: v);
        }

        coalescer.Enqueue(tenantId, "acc-1", "LISTING-HOT", availableQty: 97, version: 3);

        var flushed = await coalescer.FlushAsync(publisher);
        Assert.Equal(1, flushed);
        var body = Assert.Single(pushedBodies);
        Assert.Contains("\"quantity\":90", body, StringComparison.Ordinal);
    }

    [Fact]
    public void OutboundUrlValidator_Blocks_Ssrf_Metadata_Private_And_NonHttp_Schemes()
    {
        // Cloud metadata 169.254.169.254 is ALWAYS blocked (even in local dev mode)
        Assert.Throws<ArgumentException>(() =>
            OutboundUrlValidator.ValidateAndParse("http://169.254.169.254/latest/meta-data/", allowLoopbackAndPrivate: true));
        Assert.Throws<ArgumentException>(() =>
            OutboundUrlValidator.ValidateAndParse("https://169.254.169.254/computeMetadata/v1/", allowLoopbackAndPrivate: true));

        // Non-HTTP schemes are always blocked
        Assert.Throws<ArgumentException>(() =>
            OutboundUrlValidator.ValidateAndParse("file:///etc/passwd", allowLoopbackAndPrivate: true));

        // Plaintext HTTP, loopback, and RFC-1918 private ranges are blocked in production mode
        Assert.Throws<ArgumentException>(() =>
            OutboundUrlValidator.ValidateAndParse("http://api.example.com", allowLoopbackAndPrivate: false));
        Assert.Throws<ArgumentException>(() =>
            OutboundUrlValidator.ValidateAndParse("https://127.0.0.1/admin", allowLoopbackAndPrivate: false));
        Assert.Throws<ArgumentException>(() =>
            OutboundUrlValidator.ValidateAndParse("https://10.0.0.5/internal", allowLoopbackAndPrivate: false));
        Assert.Throws<ArgumentException>(() =>
            OutboundUrlValidator.ValidateAndParse("https://localhost:3000/admin-api", allowLoopbackAndPrivate: false));

        // Valid public HTTPS endpoint succeeds
        var valid = OutboundUrlValidator.ValidateAndParse("https://api.allegro.pl/orders", allowLoopbackAndPrivate: false);
        Assert.Equal("api.allegro.pl", valid.Host);
    }

    [Fact]
    public async Task ExecutionModePolicy_Intercepts_All_Outbound_Writes_In_Shadow_And_Allows_In_Live()
    {
        var httpCalls = 0;
        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4-LIVE");

        await using var provider = BuildProvider(req =>
        {
            Interlocked.Increment(ref httpCalls);
            if (req.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"trackingNumber":"LIVE-TRK-1","labelBase64":"{{Convert.ToBase64String(pdfBytes)}}","format":"PDF","carrierReference":"REF-1"}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var tenantId = TenantId.New();
        var currentMode = TenantExecutionMode.Shadow;
        var resolver = new InMemoryModeResolver(_ => currentMode);
        var intercepts = new List<ShadowInterceptRecord>();

        var publisher = new ExecutionModeListingPublisher(
            provider.GetRequiredService<IListingPublisher>(), resolver, intercepts.Add);
        var carrier = new ExecutionModeCarrierGateway(
            provider.GetRequiredService<ICarrierGateway>(), resolver, intercepts.Add);

        var shipment = new CanonicalShipmentRequest(
            tenantId, "acc-1", Guid.CreateVersion7(), "Jane Doe", "Main 1", "00-001", "Warsaw", "PL", 1.0m);

        // Shadow Mode: ZERO HTTP calls sent; explicit ShadowIntercepted / ShadowSimulated returned
        Assert.IsType<ListingSyncOutcome.ShadowIntercepted>(await publisher.PushStockAsync(tenantId, "acc-1", "LST-1", 42));
        Assert.IsType<ListingSyncOutcome.ShadowIntercepted>(await publisher.PushPriceAsync(tenantId, "acc-1", "LST-1", 19.99m, "USD"));
        Assert.IsType<ListingSyncOutcome.ShadowIntercepted>(await publisher.PushTrackingAsync(tenantId, "acc-1", "ORD-1", "inpost", "TRK-1"));
        var simLabel = Assert.IsType<LabelCreationOutcome.ShadowSimulated>(await carrier.CreateLabelAsync(shipment, "lbl-shadow"));
        Assert.StartsWith("SHADOW-", simLabel.TrackingNumber, StringComparison.Ordinal);
        Assert.Equal(0, httpCalls);
        Assert.Equal(4, intercepts.Count);

        // Cutover to Live Mode: exact same pipeline now executes real HTTP calls
        currentMode = TenantExecutionMode.Live;
        Assert.IsType<ListingSyncOutcome.Updated>(await publisher.PushStockAsync(tenantId, "acc-1", "LST-1", 42));
        var liveLabel = Assert.IsType<LabelCreationOutcome.Created>(await carrier.CreateLabelAsync(shipment, "lbl-live"));
        Assert.Equal("LIVE-TRK-1", liveLabel.TrackingNumber);
        Assert.Equal(2, httpCalls);
    }

    private sealed class InMemoryModeResolver(Func<TenantId, TenantExecutionMode> lookup) : ITenantExecutionModeResolver
    {
        public ValueTask<TenantExecutionMode> GetExecutionModeAsync(TenantId tenantId, CancellationToken ct = default) =>
            ValueTask.FromResult(lookup(tenantId));
    }

    private static ServiceProvider BuildProvider(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        int rateLimitPermitLimit = 50)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Sandbox:BaseUrl"] = "https://sandbox.test",
                ["Connectors:Sandbox:WebhookSecret"] = WebhookSecret,
                ["Connectors:Sandbox:RateLimitPermitLimit"] = rateLimitPermitLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Connectors:Sandbox:RateLimitTokensPerPeriod"] = rateLimitPermitLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Connectors:Sandbox:RateLimitReplenishmentSeconds"] = "60",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSandboxConnector(config, () => new StubHttpMessageHandler(responder));
        return services.BuildServiceProvider();
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
