using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.Catalog.Contracts;
using OmniHub.Platform.Data;

namespace OmniHub.Catalog.Module;

public static class CatalogModule
{
    public static IServiceCollection AddCatalogModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDataPlaneMigrations(typeof(CatalogModule).Assembly);
        services.AddScoped<ICatalogService, CatalogService>();
        return services;
    }

    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder endpoints)
    {
        return endpoints;
    }
}
