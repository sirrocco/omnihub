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
        services.TryAddScoped<IOperationContext, DefaultOperationContext>();
        services.AddControlPlaneMigrations(typeof(ControlPlaneModule).Assembly);
        services.AddDataProtection().SetApplicationName("OmniHub");
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>, ConfigurePostgresDataProtectionKeys>();
        services.AddScoped<TenantDirectory>();
        services.AddScoped<ITenantDirectory>(sp => sp.GetRequiredService<TenantDirectory>());
        services.AddScoped<ITenantExecutionModeResolver>(sp => sp.GetRequiredService<TenantDirectory>());
        services.AddScoped<IIdentityService, IdentityService>();
        return services;
    }

    public static IEndpointRouteBuilder MapControlPlaneEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/tenants").WithTags("ControlPlane");

        group.MapPost("/", async (CreateTenantCommand cmd, ITenantDirectory directory, CancellationToken ct) =>
        {
            var tenant = await directory.CreateTenantAsync(cmd, ct).ConfigureAwait(false);
            return TypedResults.Created($"/api/tenants/by-slug/{tenant.Slug}", tenant);
        }).WithMetadata(OperationRiskMetadata.FinancialOrSecurityImpact);

        group.MapGet("/by-slug/{slug}", async (string slug, ITenantDirectory directory, CancellationToken ct) =>
        {
            var tenant = await directory.FindBySlugAsync(slug, ct).ConfigureAwait(false);
            return tenant is null ? Results.NotFound() : TypedResults.Ok(tenant);
        }).WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapPut("/{tenantId:guid}/execution-mode", async (
            Guid tenantId,
            SetExecutionModeRequest req,
            ITenantDirectory directory,
            CancellationToken ct) =>
        {
            var updated = await directory.SetExecutionModeAsync(new TenantId(tenantId), req.ExecutionMode, ct).ConfigureAwait(false);
            return updated is null ? Results.NotFound() : TypedResults.Ok(updated);
        }).WithMetadata(OperationRiskMetadata.NaturallyIdempotentFinancialOrSecurityImpact);

        // Platform-admin / BFF identity endpoints (protected by X-OmniHub-Admin-Key or PlatformAdmin session in OmniHub.Api)
        group.MapPost("/{tenantId:guid}/members", async (
            Guid tenantId,
            AdminProvisionMemberRequest req,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            var created = await identity.ProvisionMemberAsync(
                new ProvisionMemberCommand(
                    new TenantId(tenantId),
                    req.Email,
                    req.DisplayName ?? req.Email,
                    req.Password,
                    req.Role,
                    req.ExtraPermissions,
                    req.IsPlatformAdmin,
                    req.MustChangePassword),
                ct).ConfigureAwait(false);
            return TypedResults.Created($"/api/tenants/{tenantId:D}/members/{created.UserId:D}", created);
        }).WithMetadata(OperationRiskMetadata.FinancialOrSecurityImpact);

        // Internal BFF-only identity RPCs (gated EXCLUSIVELY by X-OmniHub-Admin-Key in OmniHub.Api; never exposed via EdgeProxy)
        var internalAuth = endpoints.MapGroup("/internal/auth").WithTags("InternalAuth").ExcludeFromDescription();

        internalAuth.MapPost("/authenticate", async (
            AuthenticateCommand cmd,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            var outcome = await identity.AuthenticateAsync(cmd, ct).ConfigureAwait(false);
            return outcome switch
            {
                AuthenticationOutcome.Succeeded ok => Results.Ok(ok.Session),
                AuthenticationOutcome.LockedOut locked => Results.Json(
                    new { error = "Account temporarily locked due to too many failed attempts.", lockedUntil = locked.LockedUntil },
                    statusCode: StatusCodes.Status423Locked),
                _ => Results.Unauthorized(),
            };
        });

        internalAuth.MapPost("/validate-session", async (
            ValidateSessionRequest req,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            var session = await identity.ValidateSessionAsync(req.SessionToken, req.TenantSlug, ct).ConfigureAwait(false);
            return session is null ? Results.Unauthorized() : Results.Ok(session);
        });

        internalAuth.MapPost("/revoke-session", async (
            RevokeSessionRequest req,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            await identity.RevokeSessionAsync(req.SessionToken, ct).ConfigureAwait(false);
            return Results.NoContent();
        });

        internalAuth.MapPost("/change-password", async (
            ChangeOwnPasswordCommand cmd,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            var changed = await identity.ChangeOwnPasswordAsync(cmd, ct).ConfigureAwait(false);
            return changed ? Results.NoContent() : Results.Unauthorized();
        });

        // Tenant-scoped Team & RBAC management endpoints (UsersManage enforced centrally via RequiredPermissionMetadata)
        var teamGroup = endpoints.MapGroup("/api/team")
            .WithTags("Team")
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.UsersManage))
            .WithMetadata(OperationRiskMetadata.FinancialOrSecurityImpact);

        teamGroup.MapGet("/members", async (
            ITenantContext tenant,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            var members = await identity.ListMembersAsync(tenant.TenantId, ct).ConfigureAwait(false);
            // Redact global isPlatformAdmin flag on tenant-scoped responses to prevent privilege discovery.
            return Results.Ok(members.Select(m => m with { IsPlatformAdmin = false }).ToArray());
        }).WithMetadata(OperationRiskMetadata.ReadOnly);

        teamGroup.MapPost("/members", async (
            TenantProvisionMemberRequest req,
            ITenantContext tenant,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            var created = await identity.ProvisionMemberAsync(
                new ProvisionMemberCommand(
                    tenant.TenantId,
                    req.Email,
                    req.DisplayName ?? req.Email,
                    req.TemporaryPassword,
                    req.Role,
                    req.ExtraPermissions,
                    IsPlatformAdmin: false, // Tenant Admins can never grant Platform Admin
                    MustChangePassword: true),
                ct).ConfigureAwait(false);

            return Results.Created($"/api/team/members/{created.UserId:D}", created with { IsPlatformAdmin = false });
        });

        teamGroup.MapPut("/members/{userId:guid}", async (
            Guid userId,
            TenantUpdateMemberRequest req,
            ITenantContext tenant,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            var updated = await identity.UpdateMemberAccessAsync(
                new UpdateMemberAccessCommand(
                    tenant.TenantId,
                    userId,
                    req.Role,
                    req.ExtraPermissions,
                    req.Disabled),
                ct).ConfigureAwait(false);

            return updated is null ? Results.NotFound() : Results.Ok(updated with { IsPlatformAdmin = false });
        }).WithMetadata(OperationRiskMetadata.NaturallyIdempotentFinancialOrSecurityImpact);

        teamGroup.MapPost("/members/{userId:guid}/reset-password", async (
            Guid userId,
            TenantResetPasswordRequest req,
            ITenantContext tenant,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            var ok = await identity.ResetMemberPasswordAsync(
                new ResetMemberPasswordCommand(tenant.TenantId, userId, req.TemporaryPassword),
                ct).ConfigureAwait(false);

            return ok ? Results.NoContent() : Results.NotFound();
        });

        teamGroup.MapPost("/members/{userId:guid}/revoke-sessions", async (
            Guid userId,
            ITenantContext tenant,
            IIdentityService identity,
            CancellationToken ct) =>
        {
            var revoked = await identity.RevokeAllUserSessionsAsync(userId, tenant.TenantId, ct: ct).ConfigureAwait(false);
            return Results.Ok(new { revoked });
        }).WithMetadata(OperationRiskMetadata.NaturallyIdempotentFinancialOrSecurityImpact);

        return endpoints;
    }

    private sealed record SetExecutionModeRequest(TenantExecutionMode ExecutionMode);
    private sealed record ValidateSessionRequest(string SessionToken, string TenantSlug);
    private sealed record RevokeSessionRequest(string SessionToken);

    private sealed record AdminProvisionMemberRequest(
        string Email,
        string? DisplayName,
        string? Password,
        string Role = TenantRoles.Admin,
        IReadOnlyList<string>? ExtraPermissions = null,
        bool IsPlatformAdmin = false,
        bool MustChangePassword = false);

    private sealed record TenantProvisionMemberRequest(
        string Email,
        string? DisplayName,
        string? TemporaryPassword,
        string Role = TenantRoles.Operator,
        IReadOnlyList<string>? ExtraPermissions = null);

    private sealed record TenantUpdateMemberRequest(
        string Role,
        IReadOnlyList<string>? ExtraPermissions = null,
        bool Disabled = false);

    private sealed record TenantResetPasswordRequest(string TemporaryPassword);
}
