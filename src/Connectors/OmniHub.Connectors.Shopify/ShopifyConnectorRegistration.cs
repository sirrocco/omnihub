using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using OmniHub.Connectors.Sdk;

namespace OmniHub.Connectors.Shopify;

public static class ShopifyConnectorRegistration
{
    internal const string ReadClientName = "Shopify:Read";

    public static IServiceCollection AddShopifyConnector(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<HttpMessageHandler>? primaryHandlerFactory = null)
    {
        services.Configure<ShopifyOptions>(configuration.GetSection(ShopifyOptions.SectionName));
        services.AddSingleton<ShopifyRateLimiter>();
        services.AddTransient<ShopifyAuthHandler>();

        var clientBuilder = services.AddHttpClient(ReadClientName, (sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptions<ShopifyOptions>>().Value;
            client.BaseAddress = OutboundUrlValidator.ValidateAndParse(opts.ShopBaseUrl, opts.AllowLocalEndpoints);
        })
        .AddHttpMessageHandler<ShopifyAuthHandler>();

        if (primaryHandlerFactory is not null)
        {
            clientBuilder.ConfigurePrimaryHttpMessageHandler(primaryHandlerFactory);
        }

        clientBuilder.AddStandardResilienceHandler(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(30);
            options.Retry.MaxRetryAttempts = 3;
            options.Retry.UseJitter = true;
        });

        services.AddScoped<ShopifyChannelAdapter>();
        services.AddScoped<IOrderProvider>(sp => sp.GetRequiredService<ShopifyChannelAdapter>());
        services.AddScoped<IListingPublisher>(sp => sp.GetRequiredService<ShopifyChannelAdapter>());

        return services;
    }
}
