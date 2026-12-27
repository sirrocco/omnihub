using System.Reflection;
using DbUp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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

    public Task MigrateControlPlaneAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ControlPlaneConnectionString))
        {
            throw new InvalidOperationException("Database:ControlPlaneConnectionString is not configured.");
        }

        return MigrateConnectionAsync(_options.ControlPlaneConnectionString, MigrationPlane.ControlPlane, ct);
    }

    public Task MigrateConnectionAsync(string connectionString, MigrationPlane plane, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var assemblies = _registrations
            .Where(r => r.Plane == plane)
            .Select(r => r.Assembly)
            .Distinct()
            .ToArray();

        if (assemblies.Length == 0)
        {
            return Task.CompletedTask;
        }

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

        return Task.CompletedTask;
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
