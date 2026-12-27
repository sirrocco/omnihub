using OmniHub.Platform.Abstractions;

namespace OmniHub.ControlPlane.Contracts;

public sealed record TenantDescriptor(
    TenantId TenantId,
    string Slug,
    string Name,
    string CellId,
    TenantExecutionMode ExecutionMode = TenantExecutionMode.Shadow);

public sealed record CreateTenantCommand(
    string Slug,
    string Name,
    string CellId = "shared-1",
    TenantExecutionMode ExecutionMode = TenantExecutionMode.Shadow);

public interface ITenantDirectory
{
    Task<TenantDescriptor> CreateTenantAsync(CreateTenantCommand command, CancellationToken ct = default);
    Task<TenantDescriptor?> FindBySlugAsync(string slug, CancellationToken ct = default);
    Task<TenantDescriptor?> FindByIdAsync(TenantId tenantId, CancellationToken ct = default);
    Task<TenantDescriptor?> SetExecutionModeAsync(TenantId tenantId, TenantExecutionMode mode, CancellationToken ct = default);
}
