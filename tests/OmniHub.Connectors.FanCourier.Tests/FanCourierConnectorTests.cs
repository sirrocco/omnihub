using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OmniHub.Connectors.FanCourier;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Connectors.FanCourier.Tests;

public sealed class FanCourierConnectorTests
{
    private static ServiceProvider BuildProvider(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler,
        Dictionary<string, string>? settingsOverride = null,
        int tokenBucketLimit = 30)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:FanCourier:DefaultBaseUrl"] = "https://api.fancourier.ro",
                ["Connectors:FanCourier:TokenBucketLimit"] = tokenBucketLimit.ToString(CultureInfo.InvariantCulture),
                ["Connectors:FanCourier:TokensPerPeriod"] = tokenBucketLimit.ToString(CultureInfo.InvariantCulture),
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IChannelAccountConfigResolver>(new StubAccountResolver(settingsOverride));
        services.AddFanCourierConnector(config, () => new StubHttpMessageHandler(handler));
        return services.BuildServiceProvider();
    }

    private static CanonicalShipmentRequest SampleRequest(
        TenantId tenantId,
        string serviceCode = "STANDARD",
        decimal cod = 0m,
        string? pickupPointId = null,
        LabelFormat labelFormat = LabelFormat.Pdf) =>
        new(
            TenantId: tenantId,
            ChannelAccountId: "default",
            OrderId: Guid.CreateVersion7(),
            RecipientName: "Ion Popescu",
            Street: "Str. Victoriei 12",
            PostalCode: "010061",
            City: "Bucuresti",
            CountryCode: "RO",
            WeightKg: 2.5m,
            County: "Bucuresti",
            RecipientPhone: "0722123456",
            ServiceCode: serviceCode,
            RequestedLabelFormat: labelFormat,
            LabelPaperSize: "A6",
            CashOnDeliveryAmount: cod,
            Currency: "RON",
            PickupPointId: pickupPointId,
            ParcelCount: 2);

    [Fact]
    public async Task CreateLabelAsync_MapsCodAndFanboxAndDownloadsPdfLabel()
    {
        var capturedAwbBody = string.Empty;
        var capturedLabelUrl = string.Empty;

        await using var sp = BuildProvider(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/login")
            {
                return JsonResp(HttpStatusCode.OK, """{"status":"success","data":{"token":"tok-123","expiresAt":"2099-01-01 00:00:00"}}""");
            }

            if (req.RequestUri.AbsolutePath == "/intern-awb" && req.Method == HttpMethod.Post)
            {
                capturedAwbBody = await req.Content!.ReadAsStringAsync(ct);
                return JsonResp(HttpStatusCode.OK, """{"response":[{"awbNumber":2150001234567,"cost":18.5,"errors":null}]}""");
            }

            if (req.RequestUri.AbsolutePath == "/awb/label")
            {
                capturedLabelUrl = req.RequestUri.PathAndQuery;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4 FANCOURIER")),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var scope = sp.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<ICarrierGateway>();

        var outcome = await gateway.CreateLabelAsync(
            SampleRequest(TenantId.New(), serviceCode: "FANBOX", cod: 149.90m, pickupPointId: "FANBOX-BUC-01"),
            "idem-fan-001");

        var created = Assert.IsType<LabelCreationOutcome.Created>(outcome);
        Assert.Equal("2150001234567", created.TrackingNumber);
        Assert.Equal(LabelFormat.Pdf, created.Format);
        Assert.False(created.ChannelAlreadyNotified);
        Assert.NotEmpty(created.LabelPayload);

        Assert.Contains("FANbox Cont Colector", capturedAwbBody);
        Assert.Contains("FANBOX-BUC-01", capturedAwbBody);
        Assert.Contains("[OH:idem-fan-001]", capturedAwbBody);
        Assert.Contains("RO49AAAA1B31007593840000", capturedAwbBody);
        Assert.Contains("pdf=1&format=A6", capturedLabelUrl);
    }

    [Fact]
    public async Task CreateLabelAsync_TimeoutReturnsUncertainTimeout_WithZeroDuplicatePosts()
    {
        var postAttempts = 0;

        await using var sp = BuildProvider((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/login")
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, """{"status":"success","data":{"token":"tok-123","expiresAt":"2099-01-01 00:00:00"}}"""));
            }

            if (req.RequestUri.AbsolutePath == "/intern-awb" && req.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref postAttempts);
                throw new HttpRequestException("Connection reset by peer");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var scope = sp.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<ICarrierGateway>();

        var outcome = await gateway.CreateLabelAsync(SampleRequest(TenantId.New()), "idem-timeout-1");

        var timeout = Assert.IsType<LabelCreationOutcome.UncertainTimeout>(outcome);
        Assert.Equal("idem-timeout-1", timeout.IdempotencyKey);
        Assert.Equal(1, postAttempts); // ADR-003: zero retries on SideEffect client!
    }

    [Fact]
    public async Task CreateLabelAsync_400ReturnsRejectedPermanent_And429ReturnsRetryableFailure()
    {
        var statusToReturn = HttpStatusCode.BadRequest;

        await using var sp = BuildProvider((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/login")
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, """{"status":"success","data":{"token":"tok-123","expiresAt":"2099-01-01 00:00:00"}}"""));
            }

            var resp = new HttpResponseMessage(statusToReturn);
            if (statusToReturn == HttpStatusCode.TooManyRequests)
            {
                resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            }

            return Task.FromResult(resp);
        });

        using var scope = sp.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<ICarrierGateway>();

        var badReq = await gateway.CreateLabelAsync(SampleRequest(TenantId.New()), "idem-400");
        Assert.IsType<LabelCreationOutcome.RejectedPermanent>(badReq);

        statusToReturn = HttpStatusCode.TooManyRequests;
        var throttled = await gateway.CreateLabelAsync(SampleRequest(TenantId.New()), "idem-429");
        var retryable = Assert.IsType<LabelCreationOutcome.RetryableFailure>(throttled);
        Assert.Equal(TimeSpan.FromSeconds(7), retryable.RetryAfter);
    }

    [Fact]
    public async Task ReconcileLabelAsync_FindsAwbByIdempotencyTagAndRecoversLabel()
    {
        await using var sp = BuildProvider((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/login")
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, """{"status":"success","data":{"token":"tok-123","expiresAt":"2099-01-01 00:00:00"}}"""));
            }

            if (req.RequestUri.AbsolutePath == "/reports/awb")
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK,
                    """{"status":"success","data":[{"info":{"awbNumber":2150009998887,"observation":"Fragile [OH:idem-reconcile-42]"}}]}"""));
            }

            if (req.RequestUri.AbsolutePath == "/awb/label")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4 RECOVERED")),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var scope = sp.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<ICarrierGateway>();

        var found = await gateway.ReconcileLabelAsync(TenantId.New(), "default", "idem-reconcile-42");
        var recovered = Assert.IsType<LabelReconciliationOutcome.Found>(found);
        Assert.Equal("2150009998887", recovered.Label.TrackingNumber);

        var notFound = await gateway.ReconcileLabelAsync(TenantId.New(), "default", "idem-missing-99");
        Assert.IsType<LabelReconciliationOutcome.ConfirmedNotCreated>(notFound);
    }

    [Fact]
    public async Task CancelLabelAsync_HandlesCancelledAndAlreadyPickedUp()
    {
        var deleteStatus = HttpStatusCode.OK;

        await using var sp = BuildProvider((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/login")
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, """{"status":"success","data":{"token":"tok-123","expiresAt":"2099-01-01 00:00:00"}}"""));
            }

            if (req.RequestUri.AbsolutePath == "/intern-awb" && req.Method == HttpMethod.Delete)
            {
                return Task.FromResult(new HttpResponseMessage(deleteStatus));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var scope = sp.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<ICarrierGateway>();

        var ok = await gateway.CancelLabelAsync(TenantId.New(), "default", "2150001234567");
        Assert.IsType<LabelCancellationOutcome.Cancelled>(ok);

        deleteStatus = HttpStatusCode.Conflict;
        var pickedUp = await gateway.CancelLabelAsync(TenantId.New(), "default", "2150001234567");
        Assert.IsType<LabelCancellationOutcome.AlreadyPickedUp>(pickedUp);
    }

    [Fact]
    public async Task RateLimiter_IsolatesTenantsFromEachOther()
    {
        await using var sp = BuildProvider((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/login")
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, """{"status":"success","data":{"token":"tok-123","expiresAt":"2099-01-01 00:00:00"}}"""));
            }

            if (req.RequestUri.AbsolutePath == "/intern-awb")
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, """{"response":[{"awbNumber":2150001112223,"cost":15.0,"errors":null}]}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("%PDF-1.4"u8.ToArray()) });
        }, tokenBucketLimit: 1);

        using var scope = sp.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<ICarrierGateway>();

        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        var firstA = await gateway.CreateLabelAsync(SampleRequest(tenantA), "idem-a1");
        Assert.IsType<LabelCreationOutcome.Created>(firstA);

        var secondA = await gateway.CreateLabelAsync(SampleRequest(tenantA), "idem-a2");
        Assert.IsType<LabelCreationOutcome.RetryableFailure>(secondA);

        // Tenant B still has its full bucket untouched
        var firstB = await gateway.CreateLabelAsync(SampleRequest(tenantB), "idem-b1");
        Assert.IsType<LabelCreationOutcome.Created>(firstB);
    }

    private static HttpResponseMessage JsonResp(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubAccountResolver(Dictionary<string, string>? settingsOverride) : IChannelAccountConfigResolver
    {
        public ValueTask<ChannelAccountConfig> GetRequiredConfigAsync(TenantId tenantId, string channelId, string channelAccountId, CancellationToken ct = default)
        {
            var settings = settingsOverride ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["clientId"] = "7032158",
                ["username"] = "demo_user",
                ["senderName"] = "OmniHub Demo SRL",
                ["senderPhone"] = "0722000000",
                ["senderCounty"] = "Bucuresti",
                ["senderCity"] = "Bucuresti",
                ["senderStreet"] = "Str. Depozit 1",
            };

            var secrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["password"] = "demo_pass",
                ["iban"] = "RO49AAAA1B31007593840000",
            };

            return ValueTask.FromResult(
                new ChannelAccountConfig(
                    tenantId,
                    channelId,
                    channelAccountId,
                    new Uri("https://api.fancourier.ro"),
                    AccessToken: string.Empty,
                    WebhookSecret: string.Empty,
                    Settings: settings,
                    Secrets: secrets));
        }
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
