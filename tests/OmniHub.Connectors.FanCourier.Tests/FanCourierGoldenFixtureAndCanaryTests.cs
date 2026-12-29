using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Connectors.FanCourier.Tests;

public sealed class FanCourierGoldenFixtureAndCanaryTests
{
    [Fact]
    public async Task GoldenFixture_AwbCreation_WithRomanianDiacritics_ReturnsCreatedLabel()
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fancourier_awb_response.json");
        var awbResponseJson = await File.ReadAllTextAsync(fixturePath);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:FanCourier:DefaultBaseUrl"] = "https://api.fancourier.ro",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IChannelAccountConfigResolver>(new SingleFanAccountResolver());
        services.AddFanCourierConnector(config, () => new FixtureHandler(awbResponseJson));
        await using var sp = services.BuildServiceProvider();

        var gateway = sp.GetRequiredService<ICarrierGateway>();
        var request = new CanonicalShipmentRequest(
            TenantId: TenantId.New(),
            ChannelAccountId: "default",
            OrderId: Guid.CreateVersion7(),
            RecipientName: "Andrei Mărășescu",
            Street: "Str. Mărășești nr. 5",
            PostalCode: "300086",
            City: "Timișoara",
            CountryCode: "RO",
            WeightKg: 1.8m,
            County: "Timiș",
            RecipientPhone: "0744123456",
            ServiceCode: "STANDARD",
            RequestedLabelFormat: LabelFormat.Pdf,
            LabelPaperSize: "A6",
            CashOnDeliveryAmount: 289.50m,
            Currency: "RON",
            ParcelCount: 1);

        var outcome = await gateway.CreateLabelAsync(request, "idem-golden-ro-001");
        var created = Assert.IsType<LabelCreationOutcome.Created>(outcome);
        Assert.Equal("2150009876543", created.TrackingNumber);
        Assert.Equal(LabelFormat.Pdf, created.Format);
        Assert.NotEmpty(created.LabelPayload);
    }

    [Fact]
    [Trait("Category", "LiveSandbox")]
    public async Task LiveSandbox_Canary_CreatesAndCancelsAwb_WhenCredentialsConfigured()
    {
        var clientId = Environment.GetEnvironmentVariable("OMNIHUB_SANDBOX_FANCOURIER_CLIENT_ID");
        var username = Environment.GetEnvironmentVariable("OMNIHUB_SANDBOX_FANCOURIER_USER");
        var password = Environment.GetEnvironmentVariable("OMNIHUB_SANDBOX_FANCOURIER_PASSWORD");
        if (string.IsNullOrWhiteSpace(clientId) ||
            string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrWhiteSpace(password))
        {
            // Skips cleanly locally; executed nightly in CI when FAN Courier sandbox credentials are set.
            return;
        }

        var account = new ChannelAccountConfig(
            TenantId.New(),
            "fancourier",
            "sandbox-canary",
            new Uri("https://api.fancourier.ro"),
            AccessToken: string.Empty,
            WebhookSecret: string.Empty,
            Settings: new Dictionary<string, string>
            {
                ["clientId"] = clientId,
                ["username"] = username,
                ["iban"] = "RO49AAAA1B31007593840000",
            },
            Secrets: new Dictionary<string, string>
            {
                ["password"] = password,
            });

        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IChannelAccountConfigResolver>(new SingleFanAccountResolver(account));
        services.AddFanCourierConnector(config);
        await using var sp = services.BuildServiceProvider();

        var gateway = sp.GetRequiredService<ICarrierGateway>();
        var request = new CanonicalShipmentRequest(
            TenantId: account.TenantId,
            ChannelAccountId: "sandbox-canary",
            OrderId: Guid.CreateVersion7(),
            RecipientName: "Test Canary",
            Street: "Str. Victoriei 12",
            PostalCode: "010061",
            City: "Bucuresti",
            CountryCode: "RO",
            WeightKg: 1.0m,
            County: "Bucuresti",
            RecipientPhone: "0722000000");

        var created = Assert.IsType<LabelCreationOutcome.Created>(
            await gateway.CreateLabelAsync(request, $"canary-{Guid.NewGuid():N}"));

        // Immediately cancel so sandbox stays clean
        var cancelled = await gateway.CancelLabelAsync(account.TenantId, "sandbox-canary", created.TrackingNumber);
        Assert.IsType<LabelCancellationOutcome.Cancelled>(cancelled);
    }

    private sealed class SingleFanAccountResolver(ChannelAccountConfig? custom = null) : IChannelAccountConfigResolver
    {
        public ValueTask<ChannelAccountConfig> GetRequiredConfigAsync(
            TenantId tenantId,
            string channelId,
            string channelAccountId,
            CancellationToken ct = default)
        {
            if (custom is not null)
            {
                return ValueTask.FromResult(custom);
            }

            return ValueTask.FromResult(new ChannelAccountConfig(
                tenantId,
                "fancourier",
                channelAccountId,
                new Uri("https://api.fancourier.ro"),
                AccessToken: string.Empty,
                WebhookSecret: string.Empty,
                Settings: new Dictionary<string, string>
                {
                    ["clientId"] = "7032158",
                    ["username"] = "clienttest",
                    ["iban"] = "RO49AAAA1B31007593840000",
                },
                Secrets: new Dictionary<string, string>
                {
                    ["password"] = "testing",
                }));
        }
    }

    private sealed class FixtureHandler(string awbResponseJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/login")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"status":"success","data":{"token":"tok-golden","expiresAt":"2099-01-01 00:00:00"}}""",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            if (request.RequestUri.AbsolutePath == "/intern-awb")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(awbResponseJson, Encoding.UTF8, "application/json"),
                });
            }

            if (request.RequestUri.AbsolutePath == "/awb/label")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4 GOLDEN-AWB")),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
