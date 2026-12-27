using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.ControlPlane.Contracts;
using OmniHub.Platform.Data;

namespace OmniHub.ControlPlane.Module;

public static class ControlPlaneModule
{
    public static IServiceCollection AddControlPlaneModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddControlPlaneMigrations(typeof(ControlPlaneModule).Assembly);
        services.AddScoped<ITenantDirectory, TenantDirectory>();
        return services;
    }

    public static IEndpointRouteBuilder MapControlPlaneEndpoints(this IEndpointRouteBuilder endpoints)
    {
        return endpoints;
    }
}
