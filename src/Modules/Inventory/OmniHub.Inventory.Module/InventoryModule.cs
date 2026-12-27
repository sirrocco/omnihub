using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.Inventory.Contracts;
using OmniHub.Platform.Data;

namespace OmniHub.Inventory.Module;

public static class InventoryModule
{
    public static IServiceCollection AddInventoryModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDataPlaneMigrations(typeof(InventoryModule).Assembly);
        services.AddScoped<IInventoryLedger, InventoryLedger>();
        return services;
    }

    public static IEndpointRouteBuilder MapInventoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        return endpoints;
    }
}
