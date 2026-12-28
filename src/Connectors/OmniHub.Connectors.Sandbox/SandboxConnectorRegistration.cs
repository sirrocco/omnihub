using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using OmniHub.Connectors.Sdk;
using OmniHub.Platform.Abstractions;
using Polly;

namespace OmniHub.Connectors.Sandbox;

public static class SandboxConnectorRegistration
{
    internal const string ReadClientName = "Sandbox:Read";
    internal const string SideEffectClientName = "Sandbox:SideEffect";

    public static IServiceCollection AddSandboxConnector(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<HttpMessageHandler>? primaryHandlerFactory = null)
    {
        services.Configure<SandboxOptions>(configuration.GetSection(SandboxOptions.SectionName));
        services.AddSingleton<SandboxRateLimiter>();

        var readBuilder = services.AddHttpClient(ReadClientName, (sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptions<SandboxOptions>>().Value;
            client.BaseAddress = OutboundUrlValidator.ValidateAndParse(opts.BaseUrl, opts.AllowLocalEndpoints);
        });

        if (primaryHandlerFactory is not null)
        {
            readBuilder.ConfigurePrimaryHttpMessageHandler(primaryHandlerFactory);
        }

        readBuilder.AddStandardResilienceHandler(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(30);
            options.Retry.MaxRetryAttempts = 3;
            options.Retry.UseJitter = true;
        });

        var sideEffectBuilder = services.AddHttpClient(SideEffectClientName, (sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptions<SandboxOptions>>().Value;
            client.BaseAddress = OutboundUrlValidator.ValidateAndParse(opts.BaseUrl, opts.AllowLocalEndpoints);
        });

        if (primaryHandlerFactory is not null)
        {
            sideEffectBuilder.ConfigurePrimaryHttpMessageHandler(primaryHandlerFactory);
        }

        // DDIA Ch. 8: SideEffect pipeline disables automatic retries so billable label creation never double-fires.
        sideEffectBuilder.AddResilienceHandler("sandbox-side-effect", builder =>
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

        services.AddScoped<SandboxMarketplaceAdapter>();
        services.AddScoped<IOrderProvider>(sp => sp.GetRequiredService<SandboxMarketplaceAdapter>());
        services.AddScoped<IListingPublisher>(sp => sp.GetRequiredService<SandboxMarketplaceAdapter>());
        services.AddScoped<ICarrierGateway, SandboxCarrierGateway>();

        return services;
    }
}
