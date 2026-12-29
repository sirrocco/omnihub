using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Platform.Data;

public sealed class PlatformDataOptions
{
    public const string SectionName = "Database";

    public string ControlPlaneConnectionString { get; set; } = string.Empty;
    public Dictionary<string, string> Cells { get; set; } = [];
}

internal sealed class StaticSingleCellResolver : ITenantCellResolver
{
    public const string DefaultCellId = "shared-1";

    public ValueTask<string> ResolveCellIdAsync(TenantId tenantId, CancellationToken ct = default) =>
        ValueTask.FromResult(DefaultCellId);
}

internal sealed class DefaultTenantStorageRouter : ITenantStorageRouter
{
    public string GetTenantPrefix(TenantId tenantId) => $"tenants/{tenantId}/";

    public string GetObjectKey(TenantId tenantId, string relativePath) =>
        $"{GetTenantPrefix(tenantId)}{relativePath.TrimStart('/')}";
}

internal sealed class LocalFileTenantObjectStorage(
    ITenantStorageRouter storageRouter,
    IConfiguration configuration) : ITenantObjectStorage
{
    private string RootDirectory =>
        Path.GetFullPath(configuration["Storage:LocalRootPath"] ?? Path.Combine(AppContext.BaseDirectory, ".storage"));

    public async Task<string> SaveAsync(
        TenantId tenantId,
        string relativePath,
        ReadOnlyMemory<byte> payload,
        string contentType,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new UnauthorizedAccessException("TenantId is required for object storage.");
        }

        var objectKey = storageRouter.GetObjectKey(tenantId, SanitizeRelativePath(relativePath));
        var fullPath = ResolveSafePath(tenantId, objectKey);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await File.WriteAllBytesAsync(fullPath, payload.ToArray(), ct).ConfigureAwait(false);
        return objectKey;
    }

    public async Task<byte[]?> ReadAsync(
        TenantId tenantId,
        string objectKey,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty || string.IsNullOrWhiteSpace(objectKey))
        {
            return null;
        }

        var fullPath = ResolveSafePath(tenantId, objectKey);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        return await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
    }

    private string ResolveSafePath(TenantId tenantId, string objectKey)
    {
        var expectedPrefix = storageRouter.GetTenantPrefix(tenantId);
        if (!objectKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Cross-tenant storage access denied.");
        }

        var tenantRoot = Path.GetFullPath(Path.Combine(RootDirectory, expectedPrefix));
        var candidate = Path.GetFullPath(Path.Combine(RootDirectory, objectKey));
        if (!candidate.StartsWith(tenantRoot, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Path traversal detected in storage key.");
        }

        return candidate;
    }

    private static string SanitizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid relative storage path.", nameof(relativePath));
        }

        return relativePath.Replace('\\', '/').TrimStart('/');
    }
}

internal sealed class TenantDbTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction)
    : ITenantDbTransaction
{
    public DbConnection Connection => connection;
    public DbTransaction Transaction => transaction;

    public Task CommitAsync(CancellationToken ct = default) => transaction.CommitAsync(ct);

    public Task RollbackAsync(CancellationToken ct = default) => transaction.RollbackAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync().ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class TenantDbRouter(
    ITenantCellResolver cellResolver,
    IOptions<PlatformDataOptions> options) : ITenantDbRouter, IAsyncDisposable
{
    private readonly PlatformDataOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, NpgsqlDataSource> _cellSources = new(StringComparer.Ordinal);
    private readonly Lazy<NpgsqlDataSource> _controlPlaneSource = new(() =>
    {
        var cs = options.Value.ControlPlaneConnectionString;
        if (string.IsNullOrWhiteSpace(cs))
        {
            throw new InvalidOperationException("Database:ControlPlaneConnectionString is not configured.");
        }

        return NpgsqlDataSource.Create(cs);
    });

    public async Task<DbConnection> OpenConnectionAsync(TenantId tenantId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        var cellId = await cellResolver.ResolveCellIdAsync(tenantId, ct).ConfigureAwait(false);
        var source = GetCellDataSource(cellId);
        return await source.OpenConnectionAsync(ct).ConfigureAwait(false);
    }

    public async Task<ITenantDbTransaction> BeginTransactionAsync(TenantId tenantId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        var cellId = await cellResolver.ResolveCellIdAsync(tenantId, ct).ConfigureAwait(false);
        var source = GetCellDataSource(cellId);
        var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            return new TenantDbTransaction(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<DbConnection> OpenCellConnectionAsync(string cellId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cellId))
        {
            throw new ArgumentException("CellId cannot be empty.", nameof(cellId));
        }

        var source = GetCellDataSource(cellId.Trim());
        return await source.OpenConnectionAsync(ct).ConfigureAwait(false);
    }

    public async Task<ITenantDbTransaction> BeginCellTransactionAsync(string cellId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cellId))
        {
            throw new ArgumentException("CellId cannot be empty.", nameof(cellId));
        }

        var source = GetCellDataSource(cellId.Trim());
        var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            return new TenantDbTransaction(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<DbConnection> OpenControlPlaneConnectionAsync(CancellationToken ct = default) =>
        await _controlPlaneSource.Value.OpenConnectionAsync(ct).ConfigureAwait(false);

    private NpgsqlDataSource GetCellDataSource(string cellId) =>
        _cellSources.GetOrAdd(cellId, id =>
        {
            if (!_options.Cells.TryGetValue(id, out var connectionString) || string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException($"Connection string for cell '{id}' is not configured.");
            }

            return NpgsqlDataSource.Create(connectionString);
        });

    public async ValueTask DisposeAsync()
    {
        foreach (var source in _cellSources.Values)
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }

        if (_controlPlaneSource.IsValueCreated)
        {
            await _controlPlaneSource.Value.DisposeAsync().ConfigureAwait(false);
        }
    }
}

public static class PlatformDataRegistration
{
    public static IServiceCollection AddPlatformData(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<PlatformDataOptions>(configuration.GetSection(PlatformDataOptions.SectionName));
        services.AddSingleton<ITenantCellResolver, StaticSingleCellResolver>();
        services.AddSingleton<ITenantStorageRouter, DefaultTenantStorageRouter>();
        services.AddSingleton<ITenantObjectStorage, LocalFileTenantObjectStorage>();
        services.AddSingleton<ITenantDbRouter, TenantDbRouter>();
        services.AddSingleton<IDatabaseMigrator, DbUpDatabaseMigrator>();
        return services;
    }
}
