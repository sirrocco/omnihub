using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using OmniHub.Connectors.Sdk;

namespace OmniHub.Connectors.Vendure;

public static class VendureConnectorRegistration
{
    internal const string ReadClientName = "Vendure:Read";

    public static IServiceCollection AddVendureConnector(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<HttpMessageHandler>? primaryHandlerFactory = null)
    {
        services.Configure<VendureOptions>(configuration.GetSection(VendureOptions.SectionName));
        services.AddSingleton<VendureRateLimiter>();
        services.AddSingleton<VendureTokenCache>();
        services.AddTransient<VendureAuthHandler>();

        var clientBuilder = services.AddHttpClient(ReadClientName, (sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptions<VendureOptions>>().Value;
            client.BaseAddress = OutboundUrlValidator.ValidateAndParse(opts.AdminApiUrl, opts.AllowLocalEndpoints);
        })
        .AddHttpMessageHandler<VendureAuthHandler>();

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

        services.AddScoped<VendureChannelAdapter>();
        services.AddScoped<IOrderProvider>(sp => sp.GetRequiredService<VendureChannelAdapter>());
        services.AddScoped<IListingPublisher>(sp => sp.GetRequiredService<VendureChannelAdapter>());
        services.AddScoped<IListingCatalogProvider>(sp => sp.GetRequiredService<VendureChannelAdapter>());
        services.AddSingleton<IChannelDescriptor, VendureChannelDescriptor>();

        return services;
    }
}

internal sealed class VendureChannelDescriptor : IChannelDescriptor
{
    public string ChannelId => VendureMapper.Channel;
    public string DisplayName => "Vendure Webstore (GraphQL)";
    public string Kind => "Webstore";
    public bool SupportsListingSync => true;

    public IReadOnlyList<ChannelFieldDescriptor> ConfigFields { get; } =
    [
        new("baseUrl", "Admin GraphQL API URL", ChannelFieldKind.Url, Required: true,
            Placeholder: "http://localhost:3000/admin-api",
            HelpText: "Full URL to your Vendure /admin-api endpoint."),
        new("adminUsername", "Admin Username", ChannelFieldKind.Text, Required: true,
            Placeholder: "superadmin"),
        new("adminPassword", "Admin Password", ChannelFieldKind.Secret, Required: true,
            Placeholder: "••••••••"),
        new("webhookSecret", "Webhook HMAC Secret", ChannelFieldKind.Secret, Required: false,
            Placeholder: "vendure-webhook-secret"),
    ];
}
