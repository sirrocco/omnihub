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

public enum TenantExecutionMode
{
    /// <summary>
    /// Safe onboarding / kill-switch mode: inbound reads and internal ledger mutations run normally,
    /// while all outbound marketplace writes and billable courier side effects are intercepted and logged.
    /// </summary>
    Shadow,

    /// <summary>
    /// Standard production execution with outbound marketplace sync and live courier label creation enabled.
    /// </summary>
    Live,
}

public interface ITenantExecutionModeResolver
{
    /// <summary>
    /// Resolves the tenant's active execution mode. Must fail closed to <see cref="TenantExecutionMode.Shadow"/>
    /// if the tenant cannot be resolved.
    /// </summary>
    ValueTask<TenantExecutionMode> GetExecutionModeAsync(TenantId tenantId, CancellationToken ct = default);
}

public interface ITenantStorageRouter
{
    string GetTenantPrefix(TenantId tenantId);
    string GetObjectKey(TenantId tenantId, string relativePath);
}

public interface ITenantObjectStorage
{
    Task<string> SaveAsync(
        TenantId tenantId,
        string relativePath,
        ReadOnlyMemory<byte> payload,
        string contentType,
        CancellationToken ct = default);

    Task<byte[]?> ReadAsync(
        TenantId tenantId,
        string objectKey,
        CancellationToken ct = default);
}
