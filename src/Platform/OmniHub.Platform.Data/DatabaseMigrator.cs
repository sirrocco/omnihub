using System.Reflection;
using DbUp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace OmniHub.Platform.Data;

public enum MigrationPlane
{
    ControlPlane,
    DataPlane,
}

public sealed record MigrationAssemblyRegistration(Assembly Assembly, MigrationPlane Plane);

public interface IDatabaseMigrator
{
    Task MigrateCellAsync(string cellId, CancellationToken ct = default);
    Task MigrateAllCellsAsync(CancellationToken ct = default);
    Task MigrateControlPlaneAsync(CancellationToken ct = default);
    Task MigrateConnectionAsync(string connectionString, MigrationPlane plane, CancellationToken ct = default);
}

internal sealed class DbUpDatabaseMigrator(
    IEnumerable<MigrationAssemblyRegistration> registrations,
    IOptions<PlatformDataOptions> options) : IDatabaseMigrator
{
    private readonly IReadOnlyList<MigrationAssemblyRegistration> _registrations = [.. registrations];
    private readonly PlatformDataOptions _options = options.Value;

    public Task MigrateCellAsync(string cellId, CancellationToken ct = default)
    {
        if (!_options.Cells.TryGetValue(cellId, out var cs) || string.IsNullOrWhiteSpace(cs))
        {
            throw new InvalidOperationException($"Connection string for cell '{cellId}' is not configured.");
        }

        return MigrateConnectionAsync(cs, MigrationPlane.DataPlane, ct);
    }

    public async Task MigrateAllCellsAsync(CancellationToken ct = default)
    {
        if (_options.Cells.Count == 0)
        {
            throw new InvalidOperationException("Database:Cells must configure at least one data-plane cell.");
        }

        foreach (var (cellId, cs) in _options.Cells.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(cs))
            {
                throw new InvalidOperationException($"Connection string for cell '{cellId}' is not configured.");
            }

            await MigrateConnectionAsync(cs, MigrationPlane.DataPlane, ct).ConfigureAwait(false);
        }
    }

    public Task MigrateControlPlaneAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ControlPlaneConnectionString))
        {
            throw new InvalidOperationException("Database:ControlPlaneConnectionString is not configured.");
        }

        return MigrateConnectionAsync(_options.ControlPlaneConnectionString, MigrationPlane.ControlPlane, ct);
    }

    public async Task MigrateConnectionAsync(string connectionString, MigrationPlane plane, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var assemblies = _registrations
            .Where(r => r.Plane == plane)
            .Select(r => r.Assembly)
            .Distinct()
            .ToArray();

        if (assemblies.Length == 0)
        {
            return;
        }

        // Acquire a deterministic PostgreSQL session advisory lock per plane so overlapping deploys cannot race DDL.
        const long controlPlaneLockKey = 682741001;
        const long dataPlaneLockKey = 682741002;
        var lockKey = plane == MigrationPlane.ControlPlane ? controlPlaneLockKey : dataPlaneLockKey;

        await using var lockConn = new NpgsqlConnection(connectionString);
        await lockConn.OpenAsync(ct).ConfigureAwait(false);
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(@key);", lockConn))
        {
            lockCmd.Parameters.AddWithValue("key", lockKey);
            await lockCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        try
        {
            var journalTable = plane == MigrationPlane.ControlPlane
                ? "schema_versions_control_plane"
                : "schema_versions_data_plane";

            var builder = DeployChanges.To
                .PostgresqlDatabase(connectionString)
                .JournalToPostgresqlTable("public", journalTable)
                .WithTransactionPerScript()
                .LogToNowhere();

            foreach (var assembly in assemblies)
            {
                builder = builder.WithScriptsEmbeddedInAssembly(
                    assembly,
                    scriptName => scriptName.Contains(".Migrations.", StringComparison.Ordinal)
                                  && scriptName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase));
            }

            var result = builder.Build().PerformUpgrade();
            if (!result.Successful)
            {
                throw new InvalidOperationException(
                    $"Database migration failed for {plane}: {result.Error?.Message}",
                    result.Error);
            }
        }
        finally
        {
            await using var unlockCmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@key);", lockConn);
            unlockCmd.Parameters.AddWithValue("key", lockKey);
            await unlockCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}

public static class DatabaseMigrationServiceCollectionExtensions
{
    public static IServiceCollection AddDataPlaneMigrations(this IServiceCollection services, Assembly assembly)
    {
        services.AddSingleton(new MigrationAssemblyRegistration(assembly, MigrationPlane.DataPlane));
        return services;
    }

    public static IServiceCollection AddControlPlaneMigrations(this IServiceCollection services, Assembly assembly)
    {
        services.AddSingleton(new MigrationAssemblyRegistration(assembly, MigrationPlane.ControlPlane));
        return services;
    }
}
