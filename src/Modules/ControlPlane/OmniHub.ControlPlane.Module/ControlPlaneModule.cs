using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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
        var group = endpoints.MapGroup("/api/tenants");

        group.MapPost("/", async (CreateTenantCommand cmd, ITenantDirectory directory, CancellationToken ct) =>
        {
            var tenant = await directory.CreateTenantAsync(cmd, ct).ConfigureAwait(false);
            return TypedResults.Created($"/api/tenants/by-slug/{tenant.Slug}", tenant);
        });

        group.MapGet("/by-slug/{slug}", async (string slug, ITenantDirectory directory, CancellationToken ct) =>
        {
            var tenant = await directory.FindBySlugAsync(slug, ct).ConfigureAwait(false);
            return tenant is null ? Results.NotFound() : TypedResults.Ok(tenant);
        });

        return endpoints;
    }
}
