using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace OmniHub.ControlPlane.Module;

public static class ControlPlaneModule
{
    public static IServiceCollection AddControlPlaneModule(this IServiceCollection services)
    {
        return services;
    }

    public static IEndpointRouteBuilder MapControlPlaneEndpoints(this IEndpointRouteBuilder endpoints)
    {
        return endpoints;
    }
}
