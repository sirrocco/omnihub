using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.Integrations.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Integrations.Module;

public static class IntegrationsModule
{
    private static readonly Guid DefaultWarehouseId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid DefaultBinId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    public static IServiceCollection AddIntegrationsModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDataPlaneMigrations(typeof(IntegrationsModule).Assembly);
        services.AddSingleton<IChannelAccountStore, PostgresChannelAccountStore>();
        services.AddSingleton<ISyncJobStore, PostgresSyncJobStore>();
        return services;
    }

    public static IEndpointRouteBuilder MapIntegrationsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/integrations")
            .WithTags("Integrations")
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.IntegrationsManage))
            .WithMetadata(OperationRiskMetadata.FinancialOrSecurityImpact);

        group.MapGet("/channels", (IChannelAccountStore store) =>
            TypedResults.Ok(store.ListChannelDescriptors()))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapGet("/accounts", async (ITenantContext tenant, IChannelAccountStore store, CancellationToken ct) =>
            TypedResults.Ok(await store.ListAccountsAsync(tenant.TenantId, ct).ConfigureAwait(false)))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapPost("/accounts/{channelId}", async (
            string channelId,
            SaveChannelAccountRequest req,
            ITenantContext tenant,
            IChannelAccountStore store,
            CancellationToken ct) =>
        {
            var descriptor = store.FindChannelDescriptor(channelId);
            if (descriptor is null)
            {
                return Results.NotFound(new { error = $"Unknown channel '{channelId}'." });
            }

            if (string.IsNullOrWhiteSpace(req.DisplayName))
            {
                return Results.BadRequest(new { error = "Store Name is required." });
            }

            var (baseUrl, settings, secrets) = PartitionFields(descriptor, req.Fields);
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return Results.BadRequest(new { error = "Store / API URL (baseUrl) is required." });
            }

            var created = await store.CreateAccountAsync(
                new CreateChannelAccountCommand(
                    tenant.TenantId,
                    descriptor.ChannelId,
                    req.DisplayName.Trim(),
                    baseUrl,
                    settings,
                    secrets,
                    req.Enabled ?? true),
                ct).ConfigureAwait(false);

            return Results.Created($"/api/integrations/accounts/{created.ChannelId}/{created.AccountId}", created);
        });

        group.MapPut("/accounts/{channelId}/{accountId}", async (
            string channelId,
            string accountId,
            SaveChannelAccountRequest req,
            ITenantContext tenant,
            IChannelAccountStore store,
            CancellationToken ct) =>
        {
            var descriptor = store.FindChannelDescriptor(channelId);
            if (descriptor is null)
            {
                return Results.NotFound(new { error = $"Unknown channel '{channelId}'." });
            }

            var (baseUrl, settings, secrets) = PartitionFields(descriptor, req.Fields);
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return Results.BadRequest(new { error = "Store / API URL (baseUrl) is required." });
            }

            var saved = await store.UpsertAccountAsync(
                new UpsertChannelAccountCommand(
                    tenant.TenantId,
                    descriptor.ChannelId,
                    accountId,
                    string.IsNullOrWhiteSpace(req.DisplayName) ? accountId : req.DisplayName,
                    baseUrl,
                    settings,
                    secrets,
                    req.Enabled ?? true),
                ct).ConfigureAwait(false);

            return Results.Ok(saved);
        }).WithMetadata(OperationRiskMetadata.NaturallyIdempotentFinancialOrSecurityImpact);

        group.MapDelete("/accounts/{channelId}/{accountId}", async (
            string channelId,
            string accountId,
            ITenantContext tenant,
            IChannelAccountStore store,
            CancellationToken ct) =>
        {
            var deleted = await store.DeleteAccountAsync(tenant.TenantId, channelId, accountId, ct).ConfigureAwait(false);
            return deleted ? Results.NoContent() : Results.NotFound();
        }).WithMetadata(OperationRiskMetadata.NaturallyIdempotentFinancialOrSecurityImpact);

        group.MapPost("/{channelId}/sync-listings", async (
            string channelId,
            SyncListingsRequest? req,
            ITenantContext tenant,
            IChannelAccountStore store,
            ISyncJobStore jobStore,
            CancellationToken ct) =>
        {
            var descriptor = store.FindChannelDescriptor(channelId);
            if (descriptor is null || !descriptor.SupportsListingSync)
            {
                return Results.NotFound(new { error = $"Channel '{channelId}' does not support automated listing sync." });
            }

            var accountId = string.IsNullOrWhiteSpace(req?.ChannelAccountId) ? "default" : req.ChannelAccountId.Trim();
            var warehouseId = req?.WarehouseId is { } wid && wid != Guid.Empty ? wid : DefaultWarehouseId;
            var binId = req?.BinId is { } bid && bid != Guid.Empty ? bid : DefaultBinId;

            var job = await jobStore.EnqueueListingSyncAsync(
                new EnqueueListingSyncCommand(
                    tenant.TenantId,
                    descriptor.ChannelId,
                    accountId,
                    req?.CreateMissingSkus ?? false,
                    req?.ImportInitialStock ?? false,
                    req?.RetryUnmappedOrders ?? true,
                    warehouseId,
                    binId),
                ct).ConfigureAwait(false);

            return Results.Accepted($"/api/integrations/sync-jobs/{job.JobId}", job);
        }).WithMetadata(OperationRiskMetadata.ExternalSideEffect);

        group.MapPost("/{channelId}/sync-orders", async (
            string channelId,
            SyncOrdersRequest? req,
            ITenantContext tenant,
            IChannelAccountStore store,
            ISyncJobStore jobStore,
            CancellationToken ct) =>
        {
            var descriptor = store.FindChannelDescriptor(channelId);
            if (descriptor is null)
            {
                return Results.NotFound(new { error = $"Unknown channel '{channelId}'." });
            }

            var accountId = string.IsNullOrWhiteSpace(req?.ChannelAccountId) ? "default" : req.ChannelAccountId.Trim();
            var warehouseId = req?.WarehouseId is { } wid && wid != Guid.Empty ? wid : DefaultWarehouseId;

            var job = await jobStore.EnqueueOrderSyncAsync(
                new EnqueueOrderSyncCommand(
                    tenant.TenantId,
                    descriptor.ChannelId,
                    accountId,
                    req?.SinceIso,
                    warehouseId),
                ct).ConfigureAwait(false);

            return Results.Accepted($"/api/integrations/sync-jobs/{job.JobId}", job);
        }).WithMetadata(OperationRiskMetadata.ExternalSideEffect);

        group.MapGet("/sync-jobs/{jobId:guid}", async (
            Guid jobId,
            ITenantContext tenant,
            ISyncJobStore jobStore,
            CancellationToken ct) =>
        {
            var job = await jobStore.GetJobAsync(tenant.TenantId, jobId, ct).ConfigureAwait(false);
            return job is null ? Results.NotFound() : Results.Ok(job);
        }).WithMetadata(OperationRiskMetadata.ReadOnly);

        return endpoints;
    }

    private static (string? BaseUrl, Dictionary<string, string> Settings, Dictionary<string, string> Secrets) PartitionFields(
        ChannelDescriptorDto descriptor,
        Dictionary<string, string>? submittedFields)
    {
        var fields = submittedFields ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var secrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? baseUrl = null;

        foreach (var field in descriptor.ConfigFields)
        {
            if (!fields.TryGetValue(field.Key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (string.Equals(field.Key, "baseUrl", StringComparison.OrdinalIgnoreCase))
            {
                baseUrl = value.Trim();
            }
            else if (string.Equals(field.Kind, "secret", StringComparison.OrdinalIgnoreCase))
            {
                secrets[field.Key] = value.Trim();
            }
            else
            {
                settings[field.Key] = value.Trim();
            }
        }

        return (baseUrl, settings, secrets);
    }

    private sealed record SaveChannelAccountRequest(
        string? DisplayName,
        Dictionary<string, string>? Fields,
        bool? Enabled = true);

    private sealed record SyncListingsRequest(
        string? ChannelAccountId = null,
        bool CreateMissingSkus = false,
        bool ImportInitialStock = false,
        bool RetryUnmappedOrders = true,
        Guid? WarehouseId = null,
        Guid? BinId = null);

    private sealed record SyncOrdersRequest(
        string? ChannelAccountId = null,
        string? SinceIso = null,
        Guid? WarehouseId = null);
}
