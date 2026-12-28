using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OmniHub.ControlPlane.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.ControlPlane.Module;

public static class ControlPlaneModule
{
    public static IServiceCollection AddControlPlaneModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddControlPlaneMigrations(typeof(ControlPlaneModule).Assembly);
        services.AddDataProtection().SetApplicationName("OmniHub");
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>, ConfigurePostgresDataProtectionKeys>();
        services.AddScoped<TenantDirectory>();
        services.AddScoped<ITenantDirectory>(sp => sp.GetRequiredService<TenantDirectory>());
        services.AddScoped<ITenantExecutionModeResolver>(sp => sp.GetRequiredService<TenantDirectory>());
        return services;
    }

    public static IEndpointRouteBuilder MapControlPlaneEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/tenants").WithTags("ControlPlane");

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

        group.MapPut("/{tenantId:guid}/execution-mode", async (
            Guid tenantId,
            SetExecutionModeRequest req,
            ITenantDirectory directory,
            CancellationToken ct) =>
        {
            var updated = await directory.SetExecutionModeAsync(new TenantId(tenantId), req.ExecutionMode, ct).ConfigureAwait(false);
            return updated is null ? Results.NotFound() : TypedResults.Ok(updated);
        });

        return endpoints;
    }

    private sealed record SetExecutionModeRequest(TenantExecutionMode ExecutionMode);
}
