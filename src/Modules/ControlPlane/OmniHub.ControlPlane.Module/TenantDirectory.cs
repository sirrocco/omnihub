using System.Text.RegularExpressions;
using Dapper;
using OmniHub.ControlPlane.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.ControlPlane.Module;

internal sealed partial class TenantDirectory(
    ITenantDbRouter dbRouter,
    TimeProvider timeProvider) : ITenantDirectory, ITenantExecutionModeResolver
{
    private static readonly HashSet<string> ReservedSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "api", "webhooks", "admin", "status", "www", "auth", "cdn",
    };

    public async Task<TenantDescriptor> CreateTenantAsync(CreateTenantCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var slug = command.Slug.Trim().ToLowerInvariant();

        if (!SlugPattern().IsMatch(slug))
        {
            throw new ArgumentException("Tenant slug must be 2-48 lowercase alphanumeric characters or hyphens.", nameof(command));
        }

        if (ReservedSlugs.Contains(slug))
        {
            throw new ArgumentException($"Tenant slug '{slug}' is reserved.", nameof(command));
        }

        var tenantId = TenantId.New();
        var now = timeProvider.GetUtcNow();
        var modeToken = ToDbToken(command.ExecutionMode);

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleAsync<TenantRow>(
            new CommandDefinition(
                """
                INSERT INTO control_plane.tenants (tenant_id, slug, name, cell_id, execution_mode, created_at)
                VALUES (@TenantId, @Slug, @Name, @CellId, @ExecutionMode, @Now)
                RETURNING tenant_id AS TenantId, slug AS Slug, name AS Name, cell_id AS CellId, execution_mode AS ExecutionMode;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    Slug = slug,
                    Name = command.Name.Trim(),
                    CellId = command.CellId.Trim(),
                    ExecutionMode = modeToken,
                    Now = now,
                },
                cancellationToken: ct)).ConfigureAwait(false);

        return Map(row);
    }

    public async Task<TenantDescriptor?> FindBySlugAsync(string slug, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<TenantRow>(
            new CommandDefinition(
                """
                SELECT tenant_id AS TenantId, slug AS Slug, name AS Name, cell_id AS CellId, execution_mode AS ExecutionMode
                FROM control_plane.tenants
                WHERE slug = @Slug;
                """,
                new { Slug = slug.Trim().ToLowerInvariant() },
                cancellationToken: ct)).ConfigureAwait(false);

        return row is null ? null : Map(row);
    }

    public async Task<TenantDescriptor?> FindByIdAsync(TenantId tenantId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            return null;
        }

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<TenantRow>(
            new CommandDefinition(
                """
                SELECT tenant_id AS TenantId, slug AS Slug, name AS Name, cell_id AS CellId, execution_mode AS ExecutionMode
                FROM control_plane.tenants
                WHERE tenant_id = @TenantId;
                """,
                new { TenantId = tenantId.Value },
                cancellationToken: ct)).ConfigureAwait(false);

        return row is null ? null : Map(row);
    }

    public async Task<TenantDescriptor?> SetExecutionModeAsync(
        TenantId tenantId,
        TenantExecutionMode mode,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<TenantRow>(
            new CommandDefinition(
                """
                UPDATE control_plane.tenants
                SET execution_mode = @ExecutionMode
                WHERE tenant_id = @TenantId
                RETURNING tenant_id AS TenantId, slug AS Slug, name AS Name, cell_id AS CellId, execution_mode AS ExecutionMode;
                """,
                new { TenantId = tenantId.Value, ExecutionMode = ToDbToken(mode) },
                cancellationToken: ct)).ConfigureAwait(false);

        return row is null ? null : Map(row);
    }

    public async ValueTask<TenantExecutionMode> GetExecutionModeAsync(TenantId tenantId, CancellationToken ct = default)
    {
        // Fail closed to Shadow if tenant cannot be resolved so unconfigured tenants never fire live writes.
        var descriptor = await FindByIdAsync(tenantId, ct).ConfigureAwait(false);
        return descriptor?.ExecutionMode ?? TenantExecutionMode.Shadow;
    }

    private static string ToDbToken(TenantExecutionMode mode) => mode switch
    {
        TenantExecutionMode.Live => "LIVE",
        _ => "SHADOW",
    };

    private static TenantDescriptor Map(TenantRow row) => new(
        new TenantId(row.TenantId),
        row.Slug,
        row.Name,
        row.CellId,
        string.Equals(row.ExecutionMode, "LIVE", StringComparison.OrdinalIgnoreCase)
            ? TenantExecutionMode.Live
            : TenantExecutionMode.Shadow);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,46}[a-z0-9]$")]
    private static partial Regex SlugPattern();

    private sealed record TenantRow(Guid TenantId, string Slug, string Name, string CellId, string ExecutionMode);
}
