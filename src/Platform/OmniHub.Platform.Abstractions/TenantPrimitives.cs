namespace OmniHub.Platform.Abstractions;

/// <summary>
/// Immutable tenant identifier backed by UUIDv7 (ADR-005).
/// </summary>
public readonly record struct TenantId(Guid Value)
{
    public static TenantId Empty => new(Guid.Empty);

    public static TenantId New() => new(Guid.CreateVersion7());

    public bool IsEmpty => Value == Guid.Empty;

    public override string ToString() => Value.ToString("D");
}

public interface ITenantContext
{
    TenantId TenantId { get; }
    string? TenantSlug { get; }
}

public interface ITenantCellResolver
{
    ValueTask<string> ResolveCellIdAsync(TenantId tenantId, CancellationToken ct = default);
}

public interface ITenantStorageRouter
{
    string GetTenantPrefix(TenantId tenantId);
    string GetObjectKey(TenantId tenantId, string relativePath);
}
