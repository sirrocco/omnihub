using OmniHub.Catalog.Contracts;
using OmniHub.Connectors.Sdk;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;

namespace OmniHub.Api.Integrations;

internal static class IntegrationsEndpoints
{
    private const int MaxWebhookBodyBytes = 2 * 1024 * 1024;
    private static readonly Guid DefaultWarehouseId = Guid.Parse("00000000-0000-0000-0000-000000000001");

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

        group.MapPost("/{channelId}/sync-listings", (
            string channelId,
            SyncListingsRequest? req,
            ITenantContext tenant,
            IEnumerable<IListingCatalogProvider> providers,
            ListingSyncJobService jobService) =>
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
            var importInitialStock = req?.ImportInitialStock ?? false;
            var retryUnmappedOrders = req?.RetryUnmappedOrders ?? true;

            var job = jobService.StartJob(
                tenant.TenantId,
                provider.ChannelId,
                accountId,
                createMissingSkus,
                importInitialStock,
                retryUnmappedOrders);

            return Results.Accepted($"/api/integrations/sync-jobs/{job.JobId}", job);
        });

        group.MapGet("/sync-jobs/{jobId:guid}", (
            Guid jobId,
            ITenantContext tenant,
            ListingSyncJobService jobService) =>
        {
            var job = jobService.GetJob(tenant.TenantId, jobId);
            return job is null ? Results.NotFound() : Results.Ok(job);
        });

        group.MapPost("/{channelId}/sync-orders", async (
            string channelId,
            SyncOrdersRequest? req,
            ITenantContext tenant,
            IEnumerable<IOrderProvider> providers,
            IOrderIntake orderIntake,
            TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var normalizedChannel = channelId.Trim().ToLowerInvariant();
            var provider = providers.FirstOrDefault(p =>
                string.Equals(p.ChannelId, normalizedChannel, StringComparison.OrdinalIgnoreCase));

            if (provider is null)
            {
                return Results.NotFound(new { error = $"Channel '{normalizedChannel}' does not support order polling." });
            }

            var accountId = string.IsNullOrWhiteSpace(req?.ChannelAccountId) ? "default" : req.ChannelAccountId.Trim();
            var since = string.IsNullOrWhiteSpace(req?.SinceIso)
                ? timeProvider.GetUtcNow().AddHours(-24).ToString("O")
                : req.SinceIso.Trim();
            var warehouseId = req?.WarehouseId is { } wid && wid != Guid.Empty ? wid : DefaultWarehouseId;

            var fetchedTotal = 0;
            var ingested = 0;
            var duplicates = 0;
            var unmapped = 0;
            var reserved = 0;
            var backordered = 0;
            var cursor = new SyncCursor(since);

            for (var pageIndex = 0; pageIndex < 10; pageIndex++)
            {
                var page = await provider.PollOrdersSinceAsync(tenant.TenantId, accountId, cursor, ct)
                    .ConfigureAwait(false);

                if (page.Orders.Count == 0)
                {
                    break;
                }

                fetchedTotal += page.Orders.Count;

                foreach (var order in page.Orders)
                {
                    var result = await orderIntake.IngestAsync(ToIngestOrderCommand(order, warehouseId), ct)
                        .ConfigureAwait(false);

                    var finalStatus = result.Status;
                    if (result.AlreadyIngested || order.IsCancelled || order.IsFulfilled)
                    {
                        var lifecycle = await orderIntake.SyncExternalLifecycleAsync(
                            ToLifecycleCommand(order, webhookTopic: null), ct).ConfigureAwait(false);
                        if (lifecycle.Status is not null)
                        {
                            finalStatus = lifecycle.Status;
                        }
                    }

                    if (result.AlreadyIngested)
                    {
                        duplicates++;
                    }
                    else
                    {
                        ingested++;
                    }

                    switch (finalStatus)
                    {
                        case "RESERVED": reserved++; break;
                        case "UNMAPPED": unmapped++; break;
                        case "BACKORDERED": backordered++; break;
                    }
                }

                if (page.Orders.Count < 50 || string.Equals(page.NextCursor.Value, cursor.Value, StringComparison.Ordinal))
                {
                    break;
                }

                cursor = page.NextCursor;
            }

            return Results.Ok(new SyncOrdersResponse(
                provider.ChannelId,
                fetchedTotal,
                ingested,
                duplicates,
                reserved,
                unmapped,
                backordered,
                cursor.Value));
        });

        // Inbound marketplace webhooks: tenant + account are namespaced in the URL path (cell-ready)
        // and authenticated fail-closed by verifying the channel's HMAC signature against the stored secret.
        endpoints.MapPost("/webhooks/{channelId}/{tenantId:guid}/{accountId}", async (
            string channelId,
            Guid tenantId,
            string accountId,
            HttpRequest httpRequest,
            IEnumerable<IOrderProvider> providers,
            IOrderIntake orderIntake,
            CancellationToken ct) =>
        {
            if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(accountId))
            {
                return Results.BadRequest(new { error = "Valid tenantId and accountId are required." });
            }

            var normalizedChannel = channelId.Trim().ToLowerInvariant();
            var provider = providers.FirstOrDefault(p =>
                string.Equals(p.ChannelId, normalizedChannel, StringComparison.OrdinalIgnoreCase));

            if (provider is null)
            {
                return Results.NotFound(new { error = $"Unknown webhook channel '{normalizedChannel}'." });
            }

            var signatureHeader = normalizedChannel switch
            {
                "shopify" => httpRequest.Headers["X-Shopify-Hmac-Sha256"].FirstOrDefault(),
                "vendure" => httpRequest.Headers["X-Vendure-Signature"].FirstOrDefault(),
                _ => httpRequest.Headers["X-Webhook-Signature"].FirstOrDefault(),
            };

            if (string.IsNullOrWhiteSpace(signatureHeader))
            {
                return Results.Unauthorized();
            }

            if (httpRequest.ContentLength is > MaxWebhookBodyBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int bytesRead;
            while ((bytesRead = await httpRequest.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + bytesRead > MaxWebhookBodyBytes)
                {
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }

                buffer.Write(chunk, 0, bytesRead);
            }

            var canonical = await provider.ParseWebhookAsync(
                new TenantId(tenantId),
                accountId.Trim(),
                buffer.ToArray(),
                signatureHeader,
                ct).ConfigureAwait(false);

            var webhookTopic = httpRequest.Headers["X-Shopify-Topic"].FirstOrDefault()?.Trim().ToLowerInvariant();
            var ingestResult = await orderIntake.IngestAsync(ToIngestOrderCommand(canonical, DefaultWarehouseId), ct)
                .ConfigureAwait(false);

            var finalStatus = ingestResult.Status;
            if (ingestResult.AlreadyIngested ||
                canonical.IsCancelled ||
                canonical.IsFulfilled ||
                webhookTopic is "orders/cancelled" or "orders/fulfilled" or "orders/updated")
            {
                var lifecycle = await orderIntake.SyncExternalLifecycleAsync(
                    ToLifecycleCommand(canonical, webhookTopic), ct).ConfigureAwait(false);
                if (lifecycle.Status is not null)
                {
                    finalStatus = lifecycle.Status;
                }
            }

            return Results.Ok(new
            {
                orderId = ingestResult.OrderId,
                status = finalStatus,
                alreadyIngested = ingestResult.AlreadyIngested,
                topic = webhookTopic,
            });
        }).WithTags("Webhooks");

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

    private static OrderShippingAddressDto? MapShippingAddress(CanonicalShippingAddress? addr) =>
        addr is null
            ? null
            : new OrderShippingAddressDto(
                addr.RecipientName,
                addr.Company,
                addr.Address1,
                addr.Address2,
                addr.City,
                addr.Province,
                addr.PostalCode,
                addr.Country,
                addr.Phone);

    private static IngestOrderCommand ToIngestOrderCommand(CanonicalOrderEvent order, Guid warehouseId) =>
        new(
            order.TenantId,
            order.ChannelId,
            order.ExternalOrderId,
            warehouseId,
            order.Lines.Select(l => new IngestOrderLine(l.ExternalSku, l.Quantity, l.UnitPrice, l.Currency)).ToArray(),
            order.ExternalOrderNumber,
            order.PlacedAt,
            order.CustomerName,
            order.CustomerEmail,
            order.CustomerPhone,
            MapShippingAddress(order.ShippingAddress),
            order.TotalAmount,
            order.Currency,
            order.FinancialStatus,
            order.PaymentMethod,
            order.IsCashOnDelivery,
            order.CustomerNote);

    private static SyncExternalOrderLifecycleCommand ToLifecycleCommand(CanonicalOrderEvent order, string? webhookTopic) =>
        new(
            order.TenantId,
            order.ChannelId,
            order.ExternalOrderId,
            order.ExternalOrderNumber,
            order.PlacedAt,
            order.CustomerName,
            order.CustomerEmail,
            order.CustomerPhone,
            MapShippingAddress(order.ShippingAddress),
            order.TotalAmount,
            order.Currency,
            order.FinancialStatus,
            order.PaymentMethod,
            order.IsCashOnDelivery,
            order.CustomerNote,
            IsCancelled: order.IsCancelled || string.Equals(webhookTopic, "orders/cancelled", StringComparison.OrdinalIgnoreCase),
            CancelReason: order.CancelReason,
            IsFulfilled: order.IsFulfilled || string.Equals(webhookTopic, "orders/fulfilled", StringComparison.OrdinalIgnoreCase),
            CarrierCode: order.CarrierCode,
            TrackingNumber: order.TrackingNumber);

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
        bool ImportInitialStock = false,
        bool RetryUnmappedOrders = true);

    internal sealed record SyncListingsResponse(
        string ChannelId,
        int FetchedCount,
        int LinkedCount,
        int CreatedSkusCount,
        int RetriedOrdersCount,
        int AllocatedOrdersCount,
        IReadOnlyList<UnmatchedChannelListingDto> UnmatchedListings);

    internal sealed record SyncOrdersRequest(
        string? ChannelAccountId = null,
        string? SinceIso = null,
        Guid? WarehouseId = null);

    internal sealed record SyncOrdersResponse(
        string ChannelId,
        int FetchedCount,
        int IngestedCount,
        int DuplicateCount,
        int ReservedCount,
        int UnmappedCount,
        int BackorderedCount,
        string NextCursor);
}
