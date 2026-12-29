using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using OmniHub.Connectors.Sdk;
using Polly;

namespace OmniHub.Connectors.Shopify;

public static class ShopifyConnectorRegistration
{
    internal const string ReadClientName = "Shopify:Read";
    internal const string SideEffectClientName = "Shopify:SideEffect";

    public static IServiceCollection AddShopifyConnector(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<HttpMessageHandler>? primaryHandlerFactory = null)
    {
        services.Configure<ShopifyOptions>(configuration.GetSection(ShopifyOptions.SectionName));
        services.AddSingleton<ShopifyRateLimiter>();
        services.AddSingleton<ShopifyTokenCache>();

        var readBuilder = services.AddHttpClient(ReadClientName)
            .AddHttpMessageHandler(() => new DeprecationHeaderTelemetryHandler(ShopifyMapper.Channel));
        var sideEffectBuilder = services.AddHttpClient(SideEffectClientName)
            .AddHttpMessageHandler(() => new DeprecationHeaderTelemetryHandler(ShopifyMapper.Channel));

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

        // ADR-003: Zero automatic retries on non-idempotent side-effect endpoints (e.g. POST fulfillments).
        sideEffectBuilder.AddResilienceHandler("shopify-side-effect", builder =>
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

        services.AddScoped<ShopifyChannelAdapter>();
        services.AddScoped<IOrderProvider>(sp => sp.GetRequiredService<ShopifyChannelAdapter>());
        services.AddScoped<IListingPublisher>(sp => sp.GetRequiredService<ShopifyChannelAdapter>());
        services.AddScoped<IListingCatalogProvider>(sp => sp.GetRequiredService<ShopifyChannelAdapter>());
        services.AddScoped<IInventoryWebhookProvider>(sp => sp.GetRequiredService<ShopifyChannelAdapter>());
        services.AddSingleton<IChannelDescriptor, ShopifyChannelDescriptor>();

        return services;
    }
}

internal sealed class ShopifyChannelDescriptor : IChannelDescriptor
{
    public string ChannelId => ShopifyMapper.Channel;
    public string DisplayName => "Shopify Admin API (REST + Webhooks)";
    public string Kind => "Webstore";
    public bool SupportsListingSync => true;

    public IReadOnlyList<ChannelFieldDescriptor> ConfigFields { get; } =
    [
        new("baseUrl", "Store URL", ChannelFieldKind.Url, Required: true,
            Placeholder: "https://your-store.myshopify.com",
            HelpText: "Your permanent .myshopify.com URL (from Settings -> Domains)."),
        new("clientId", "Client ID (Dev Dashboard App)", ChannelFieldKind.Text, Required: false,
            Placeholder: "32-character Client ID",
            HelpText: "Used with Client Secret to automatically fetch and refresh 24h access tokens."),
        new("clientSecret", "Client Secret (Dev Dashboard App)", ChannelFieldKind.Secret, Required: false,
            Placeholder: "shpss_...",
            HelpText: "Exchanged via client_credentials grant; encrypted at rest."),
        new("accessToken", "Static Admin API Token (Legacy)", ChannelFieldKind.Secret, Required: false,
            Placeholder: "shpat_...",
            HelpText: "Optional: only needed if using a legacy static token instead of Client ID + Secret."),
        new("webhookSecret", "Webhook Signing Secret", ChannelFieldKind.Secret, Required: false,
            Placeholder: "Signing key from Settings -> Notifications -> Webhooks",
            HelpText: "Used to verify X-Shopify-Hmac-Sha256 on inbound webhooks."),
        new("locationId", "Inventory Location ID", ChannelFieldKind.Number, Required: false,
            Placeholder: "e.g. 68492019283",
            HelpText: "Required only in Live Mode when pushing stock back to Shopify."),
        new("currency", "Store Currency", ChannelFieldKind.Select, Required: false,
            Options: ["USD", "EUR", "GBP", "RON", "PLN"]),
        new("stockSyncMode", "Stock Sync Direction", ChannelFieldKind.Select, Required: false,
            HelpText: "PushToChannel = OmniHub is Stock Master (default). PullFromChannel = Shopify is Stock Master. Disabled = no automated stock sync.",
            Options: ["PushToChannel", "PullFromChannel", "Disabled"]),
    ];
}
