using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using OmniHub.Connectors.FanCourier.Http;
using OmniHub.Connectors.FanCourier.Mapping;
using OmniHub.Connectors.Sdk;
using Polly;

namespace OmniHub.Connectors.FanCourier;

public static class FanCourierConnectorRegistration
{
    internal const string ReadClientName = "FanCourier:Read";
    internal const string SideEffectClientName = "FanCourier:SideEffect";

    public static IServiceCollection AddFanCourierConnector(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<HttpMessageHandler>? primaryHandlerFactory = null)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.Configure<FanCourierOptions>(configuration.GetSection(FanCourierOptions.SectionName));
        services.AddSingleton<FanCourierRateLimiter>();
        services.AddSingleton<FanCourierTokenCache>();

        var readBuilder = services.AddHttpClient(ReadClientName)
            .AddHttpMessageHandler(() => new DeprecationHeaderTelemetryHandler(FanCourierMapper.CarrierCode));
        var sideEffectBuilder = services.AddHttpClient(SideEffectClientName)
            .AddHttpMessageHandler(() => new DeprecationHeaderTelemetryHandler(FanCourierMapper.CarrierCode));

        if (primaryHandlerFactory is not null)
        {
            readBuilder.ConfigurePrimaryHttpMessageHandler(primaryHandlerFactory);
            sideEffectBuilder.ConfigurePrimaryHttpMessageHandler(primaryHandlerFactory);
        }

        readBuilder.AddStandardResilienceHandler(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(30);
            options.Retry.MaxRetryAttempts = 3;
            options.Retry.UseJitter = true;
        });

        // ADR-003 & DDIA Ch. 8: Zero automatic retries on billable AWB creation & cancellation.
        sideEffectBuilder.AddResilienceHandler("fancourier-side-effect", builder =>
        {
            builder.AddTimeout(TimeSpan.FromSeconds(15));
            builder.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
            {
                FailureRatio = 0.5,
                SamplingDuration = TimeSpan.FromSeconds(30),
                MinimumThroughput = 10,
                BreakDuration = TimeSpan.FromSeconds(30),
            });
        });

        services.AddScoped<FanCourierCarrierGateway>();
        services.AddScoped<ICarrierGateway>(sp => sp.GetRequiredService<FanCourierCarrierGateway>());
        services.AddSingleton<IChannelDescriptor, FanCourierChannelDescriptor>();

        return services;
    }
}

internal sealed class FanCourierChannelDescriptor : IChannelDescriptor
{
    public string ChannelId => FanCourierMapper.CarrierCode;
    public string DisplayName => "FAN Courier (Romania)";
    public string Kind => "Courier";
    public bool SupportsListingSync => false;

    public IReadOnlyList<ChannelFieldDescriptor> ConfigFields { get; } =
    [
        new("baseUrl", "API Base URL", ChannelFieldKind.Url, Required: true,
            Placeholder: "https://api.fancourier.ro",
            HelpText: "FAN Courier SelfAWB API v2 endpoint."),
        new("clientId", "Client ID", ChannelFieldKind.Number, Required: true,
            Placeholder: "e.g. 7032158",
            HelpText: "Your FAN Courier contract Client ID."),
        new("username", "API Username", ChannelFieldKind.Text, Required: true,
            Placeholder: "selfawb_user"),
        new("password", "API Password", ChannelFieldKind.Secret, Required: true,
            Placeholder: "••••••••"),
        new("senderName", "Default Sender / Company", ChannelFieldKind.Text, Required: false,
            Placeholder: "Acme Warehouse SRL"),
        new("senderPhone", "Default Sender Phone", ChannelFieldKind.Text, Required: false,
            Placeholder: "0722000000"),
        new("senderCounty", "Default Sender County (Județ)", ChannelFieldKind.Text, Required: false,
            Placeholder: "Bucuresti"),
        new("senderCity", "Default Sender Locality", ChannelFieldKind.Text, Required: false,
            Placeholder: "Bucuresti"),
        new("senderStreet", "Default Sender Street", ChannelFieldKind.Text, Required: false,
            Placeholder: "Str. Exemplu 10"),
        new("iban", "Cont Colector (COD) IBAN", ChannelFieldKind.Secret, Required: false,
            Placeholder: "RO49AAAA1B31007593840000",
            HelpText: "Required when shipping Cash on Delivery (Cont Colector / FANbox Cont Colector)."),
    ];
}
