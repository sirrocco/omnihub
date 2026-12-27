using OmniHub.Catalog.Contracts;
using OmniHub.Connectors.Sdk;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Api.Integrations;

internal static class IntegrationsEndpoints
{
    private const int MaxSyncPages = 50;

    public static IEndpointRouteBuilder MapIntegrationsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/integrations").WithTags("Integrations");

        group.MapPost("/{channelId}/sync-listings", async (
            string channelId,
            SyncListingsRequest? req,
            ITenantContext tenant,
            IEnumerable<IListingCatalogProvider> providers,
            ICatalogService catalog,
            IOrderIntake orderIntake,
            CancellationToken ct) =>
        {
            var normalizedChannel = channelId.Trim().ToLowerInvariant();
            var provider = providers.FirstOrDefault(p =>
                string.Equals(p.ChannelId, normalizedChannel, StringComparison.OrdinalIgnoreCase));

            if (provider is null)
            {
                return Results.NotFound(new { error = $"Channel '{normalizedChannel}' does not support automated listing sync." });
            }

            var accountId = string.IsNullOrWhiteSpace(req?.ChannelAccountId) ? "default" : req.ChannelAccountId.Trim();
            var createMissingSkus = req?.CreateMissingSkus ?? false;
            var retryUnmappedOrders = req?.RetryUnmappedOrders ?? true;

            var fetched = new List<ImportedChannelListingInput>();
            SyncCursor? cursor = null;

            for (var pageIndex = 0; pageIndex < MaxSyncPages; pageIndex++)
            {
                var page = await provider.FetchListingsPageAsync(tenant.TenantId, accountId, cursor, ct).ConfigureAwait(false);
                foreach (var item in page.Listings)
                {
                    fetched.Add(new ImportedChannelListingInput(
                        item.ExternalListingId,
                        item.ExternalSku,
                        item.Title,
                        item.Price,
                        item.Currency));
                }

                if (page.NextCursor is null)
                {
                    break;
                }

                cursor = page.NextCursor;
            }

            var importResult = await catalog.ImportChannelListingsAsync(
                new ImportChannelListingsCommand(tenant.TenantId, provider.ChannelId, fetched, createMissingSkus),
                ct).ConfigureAwait(false);

            var retriedOrders = 0;
            var allocatedOrders = 0;

            if (retryUnmappedOrders && importResult.LinkedCount > 0)
            {
                var unmappedOrders = await orderIntake.ListOrdersAsync(tenant.TenantId, "UNMAPPED", ct).ConfigureAwait(false);
                foreach (var order in unmappedOrders.Where(o => string.Equals(o.ChannelId, provider.ChannelId, StringComparison.OrdinalIgnoreCase)))
                {
                    retriedOrders++;
                    var retry = await orderIntake.RetryAllocationAsync(tenant.TenantId, order.OrderId, ct).ConfigureAwait(false);
                    if (retry is not null && string.Equals(retry.Status, "RESERVED", StringComparison.Ordinal))
                    {
                        allocatedOrders++;
                    }
                }
            }

            return Results.Ok(new SyncListingsResponse(
                provider.ChannelId,
                importResult.FetchedCount,
                importResult.LinkedCount,
                importResult.CreatedSkusCount,
                retriedOrders,
                allocatedOrders,
                importResult.UnmatchedListings));
        });

        return endpoints;
    }

    internal sealed record SyncListingsRequest(
        string? ChannelAccountId = null,
        bool CreateMissingSkus = false,
        bool RetryUnmappedOrders = true);

    internal sealed record SyncListingsResponse(
        string ChannelId,
        int FetchedCount,
        int LinkedCount,
        int CreatedSkusCount,
        int RetriedOrdersCount,
        int AllocatedOrdersCount,
        IReadOnlyList<UnmatchedChannelListingDto> UnmatchedListings);
}

/// <summary>
/// Resolves per-tenant channel account credentials from structured configuration
/// (<c>ChannelAccounts:{tenantId}:{channelId}:{channelAccountId}</c>) with fail-closed semantics.
/// </summary>
internal sealed class ConfigurationChannelAccountConfigResolver(IConfiguration configuration) : IChannelAccountConfigResolver
{
    public ValueTask<ChannelAccountConfig> GetRequiredConfigAsync(
        TenantId tenantId,
        string channelId,
        string channelAccountId,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        var section = configuration.GetSection($"ChannelAccounts:{tenantId.Value}:{channelId}:{channelAccountId}");
        var baseUrlRaw = section["BaseUrl"];
        var accessToken = section["AccessToken"] ?? string.Empty;
        var webhookSecret = section["WebhookSecret"] ?? string.Empty;

        if (string.IsNullOrWhiteSpace(baseUrlRaw) || !Uri.TryCreate(baseUrlRaw, UriKind.Absolute, out var baseUrl))
        {
            throw new InvalidOperationException(
                $"No store account configuration found for channel '{channelId}' (account '{channelAccountId}').");
        }

        var settingsSection = section.GetSection("Settings");
        var settings = settingsSection.GetChildren()
            .Where(c => c.Value is not null)
            .ToDictionary(c => c.Key, c => c.Value!, StringComparer.OrdinalIgnoreCase);

        return ValueTask.FromResult(new ChannelAccountConfig(
            tenantId,
            channelId,
            channelAccountId,
            baseUrl,
            accessToken,
            webhookSecret,
            settings.Count > 0 ? settings : null));
    }
}
