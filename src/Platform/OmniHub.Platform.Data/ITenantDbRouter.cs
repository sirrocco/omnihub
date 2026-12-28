using System.Data.Common;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Platform.Data;

public interface ITenantDbTransaction : IAsyncDisposable
{
    DbConnection Connection { get; }
    DbTransaction Transaction { get; }
    Task CommitAsync(CancellationToken ct = default);
    Task RollbackAsync(CancellationToken ct = default);
}

public interface ITenantDbRouter
{
    Task<DbConnection> OpenConnectionAsync(TenantId tenantId, CancellationToken ct = default);
    Task<ITenantDbTransaction> BeginTransactionAsync(TenantId tenantId, CancellationToken ct = default);
    Task<DbConnection> OpenCellConnectionAsync(string cellId, CancellationToken ct = default);
    Task<ITenantDbTransaction> BeginCellTransactionAsync(string cellId, CancellationToken ct = default);
    Task<DbConnection> OpenControlPlaneConnectionAsync(CancellationToken ct = default);
}
