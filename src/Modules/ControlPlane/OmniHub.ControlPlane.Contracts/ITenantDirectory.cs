using OmniHub.Platform.Abstractions;

namespace OmniHub.ControlPlane.Contracts;

public sealed record TenantDescriptor(TenantId TenantId, string Slug, string CellId);

public interface ITenantDirectory
{
    Task<TenantDescriptor?> FindBySlugAsync(string slug, CancellationToken ct = default);
}
