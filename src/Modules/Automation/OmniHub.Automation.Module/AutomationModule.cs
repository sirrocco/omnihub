using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.Automation.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Automation.Module;

public static class AutomationModule
{
    public static IServiceCollection AddAutomationModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IOperationContext, DefaultOperationContext>();
        services.AddDataPlaneMigrations(typeof(AutomationModule).Assembly);
        services.AddScoped<IAutomationEngine, AutomationEngine>();
        return services;
    }

    public static IEndpointRouteBuilder MapAutomationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/automations")
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.AutomationsManage))
            .WithMetadata(OperationRiskMetadata.ReversibleWrite);

        group.MapGet("/statuses", async (ITenantContext tenant, IAutomationEngine engine, CancellationToken ct) =>
            TypedResults.Ok(await engine.ListCustomStatusesAsync(tenant.TenantId, ct).ConfigureAwait(false)))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapPost("/statuses", async (StatusRequest req, ITenantContext tenant, IAutomationEngine engine, CancellationToken ct) =>
            TypedResults.Ok(await engine.UpsertCustomStatusAsync(
                new UpsertCustomStatusCommand(tenant.TenantId, req.StatusCode, req.DisplayName, req.ColorHex, req.SortOrder), ct)
                .ConfigureAwait(false)))
            .WithMetadata(OperationRiskMetadata.NaturallyIdempotentReversibleWrite);

        group.MapGet("/rules", async (ITenantContext tenant, IAutomationEngine engine, CancellationToken ct) =>
            TypedResults.Ok(await engine.ListRulesAsync(tenant.TenantId, ct).ConfigureAwait(false)))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapPost("/rules", async (RuleRequest req, ITenantContext tenant, IAutomationEngine engine, CancellationToken ct) =>
            TypedResults.Ok(await engine.CreateRuleAsync(
                new CreateAutomationRuleCommand(tenant.TenantId, req.Name, req.TriggerEvent, req.ActionType, req.ActionTarget, req.ConditionChannelId), ct)
                .ConfigureAwait(false)))
            .WithMetadata(OperationRiskMetadata.ReversibleWrite);

        group.MapPatch("/rules/{ruleId:guid}", async (Guid ruleId, ToggleRequest req, ITenantContext tenant, IAutomationEngine engine, CancellationToken ct) =>
        {
            await engine.SetRuleEnabledAsync(tenant.TenantId, ruleId, req.Enabled, ct).ConfigureAwait(false);
            return TypedResults.NoContent();
        }).WithMetadata(OperationRiskMetadata.NaturallyIdempotentReversibleWrite);

        group.MapGet("/orders/{orderId:guid}/log", async (Guid orderId, ITenantContext tenant, IAutomationEngine engine, CancellationToken ct) =>
            TypedResults.Ok(await engine.GetOrderExecutionLogAsync(tenant.TenantId, orderId, ct).ConfigureAwait(false)))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        return endpoints;
    }

    private sealed record StatusRequest(string StatusCode, string DisplayName, string ColorHex, int SortOrder);

    private sealed record RuleRequest(
        string Name,
        string TriggerEvent,
        string ActionType,
        string ActionTarget,
        string? ConditionChannelId = null);

    private sealed record ToggleRequest(bool Enabled);
}
