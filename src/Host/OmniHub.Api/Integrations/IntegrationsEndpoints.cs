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

        group.MapGet("/channels", (IEnumerable<IChannelDescriptor> descriptors) =>
        {
            var result = descriptors
                .OrderBy(d => d.ChannelId, StringComparer.Ordinal)
                .Select(d => new ChannelDescriptorDto(
                    d.ChannelId,
                    d.DisplayName,
                    d.Kind,
                    d.SupportsListingSync,
                    d.ConfigFields.Select(f => new ChannelFieldDescriptorDto(
                        f.Key,
                        f.Label,
                        f.Kind.ToString().ToLowerInvariant(),
                        f.Required,
                        f.Placeholder,
                        f.HelpText,
                        f.Options)).ToArray()))
                .ToArray();

            return TypedResults.Ok(result);
        });

        group.MapGet("/accounts", async (ITenantContext tenant, IChannelAccountStore store, CancellationToken ct) =>
            TypedResults.Ok(await store.ListAccountsAsync(tenant.TenantId, ct).ConfigureAwait(false)));

        group.MapPost("/accounts/{channelId}", async (
            string channelId,
            SaveChannelAccountRequest req,
            ITenantContext tenant,
            IEnumerable<IChannelDescriptor> descriptors,
            IChannelAccountStore store,
            CancellationToken ct) =>
        {
            var descriptor = descriptors.FirstOrDefault(d =>
                string.Equals(d.ChannelId, channelId.Trim(), StringComparison.OrdinalIgnoreCase));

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
            IEnumerable<IChannelDescriptor> descriptors,
            IChannelAccountStore store,
            CancellationToken ct) =>
        {
            var descriptor = descriptors.FirstOrDefault(d =>
                string.Equals(d.ChannelId, channelId.Trim(), StringComparison.OrdinalIgnoreCase));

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
        });

        group.MapDelete("/accounts/{channelId}/{accountId}", async (
            string channelId,
            string accountId,
            ITenantContext tenant,
            IChannelAccountStore store,
            CancellationToken ct) =>
        {
            var deleted = await store.DeleteAccountAsync(tenant.TenantId, channelId, accountId, ct).ConfigureAwait(false);
            return deleted ? Results.NoContent() : Results.NotFound();
        });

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

    // Split submitted values strictly by the connector's declared field schema so secrets are always encrypted.
    private static (string? BaseUrl, Dictionary<string, string> Settings, Dictionary<string, string> Secrets) PartitionFields(
        IChannelDescriptor descriptor,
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
            else if (field.Kind == ChannelFieldKind.Secret)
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

    internal sealed record ChannelFieldDescriptorDto(
        string Key,
        string Label,
        string Kind,
        bool Required,
        string? Placeholder,
        string? HelpText,
        IReadOnlyList<string>? Options);

    internal sealed record ChannelDescriptorDto(
        string ChannelId,
        string DisplayName,
        string Kind,
        bool SupportsListingSync,
        IReadOnlyList<ChannelFieldDescriptorDto> ConfigFields);

    internal sealed record SaveChannelAccountRequest(
        string? DisplayName,
        Dictionary<string, string>? Fields,
        bool? Enabled = true);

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
