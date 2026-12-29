using Dapper;
using OmniHub.Catalog.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Catalog.Module;

internal sealed class CatalogService(
    ITenantDbRouter dbRouter,
    TimeProvider timeProvider) : ICatalogService
{
    public async Task<SkuDto> UpsertSkuAsync(UpsertSkuCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.SkuCode))
        {
            throw new ArgumentException("SkuCode is required.", nameof(command));
        }

        var now = timeProvider.GetUtcNow();
        var skuId = Guid.CreateVersion7();

        await using var conn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false);
        return await conn.QuerySingleAsync<SkuDto>(
            new CommandDefinition(
                """
                INSERT INTO catalog_skus (sku_id, tenant_id, sku_code, name, barcode, is_bundle, created_at, updated_at)
                VALUES (@SkuId, @TenantId, @SkuCode, @Name, @Barcode, @IsBundle, @Now, @Now)
                ON CONFLICT (tenant_id, sku_code)
                DO UPDATE SET
                    name = EXCLUDED.name,
                    barcode = EXCLUDED.barcode,
                    is_bundle = EXCLUDED.is_bundle,
                    updated_at = @Now
                RETURNING sku_id AS SkuId, sku_code AS SkuCode, name AS Name, barcode AS Barcode, is_bundle AS IsBundle;
                """,
                new
                {
                    SkuId = skuId,
                    TenantId = command.TenantId.Value,
                    SkuCode = command.SkuCode.Trim(),
                    Name = command.Name.Trim(),
                    Barcode = string.IsNullOrWhiteSpace(command.Barcode) ? null : command.Barcode.Trim(),
                    command.IsBundle,
                    Now = now,
                },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task SetBundleComponentsAsync(
        TenantId tenantId,
        Guid bundleSkuId,
        IReadOnlyList<BundleComponentInput> components,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        ArgumentNullException.ThrowIfNull(components);
        if (components.Any(c => c.Quantity <= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(components), "Component quantity must be positive.");
        }

        var merged = components
            .GroupBy(c => c.ComponentSkuId)
            .Select(g => new BundleComponentInput(g.Key, g.Sum(x => x.Quantity)))
            .ToArray();

        await using var tx = await dbRouter.BeginTransactionAsync(tenantId, ct).ConfigureAwait(false);

        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE catalog_skus
                SET is_bundle = TRUE, updated_at = @Now
                WHERE tenant_id = @TenantId AND sku_id = @BundleSkuId;

                DELETE FROM catalog_bundle_components
                WHERE tenant_id = @TenantId AND bundle_sku_id = @BundleSkuId;
                """,
                new { TenantId = tenantId.Value, BundleSkuId = bundleSkuId, Now = timeProvider.GetUtcNow() },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        if (merged.Length > 0)
        {
            await tx.Connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO catalog_bundle_components (tenant_id, bundle_sku_id, component_sku_id, quantity)
                    SELECT @TenantId, @BundleSkuId, c.component_sku_id, c.qty
                    FROM unnest(@ComponentSkuIds::uuid[], @Quantities::bigint[]) AS c(component_sku_id, qty);
                    """,
                    new
                    {
                        TenantId = tenantId.Value,
                        BundleSkuId = bundleSkuId,
                        ComponentSkuIds = merged.Select(m => m.ComponentSkuId).ToArray(),
                        Quantities = merged.Select(m => m.Quantity).ToArray(),
                    },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<ChannelListingDto> UpsertChannelListingAsync(UpsertChannelListingCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        if (command.PackMultiplier <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "PackMultiplier must be positive.");
        }

        var now = timeProvider.GetUtcNow();
        var listingId = Guid.CreateVersion7();
        var accountId = string.IsNullOrWhiteSpace(command.ChannelAccountId) ? "default" : command.ChannelAccountId.Trim();

        await using var conn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false);
        return await conn.QuerySingleAsync<ChannelListingDto>(
            new CommandDefinition(
                """
                INSERT INTO catalog_channel_listings (
                    listing_id, tenant_id, channel_id, channel_account_id, external_listing_id, external_sku,
                    sku_id, pack_multiplier, price, currency, active, created_at, updated_at
                )
                VALUES (
                    @ListingId, @TenantId, @ChannelId, @ChannelAccountId, @ExternalListingId, @ExternalSku,
                    @SkuId, @PackMultiplier, @Price, @Currency, TRUE, @Now, @Now
                )
                ON CONFLICT (tenant_id, channel_id, channel_account_id, external_sku)
                DO UPDATE SET
                    external_listing_id = EXCLUDED.external_listing_id,
                    sku_id = EXCLUDED.sku_id,
                    pack_multiplier = EXCLUDED.pack_multiplier,
                    price = EXCLUDED.price,
                    currency = EXCLUDED.currency,
                    active = TRUE,
                    updated_at = @Now
                RETURNING listing_id AS ListingId, channel_id AS ChannelId, external_listing_id AS ExternalListingId,
                          external_sku AS ExternalSku, sku_id AS SkuId, pack_multiplier AS PackMultiplier,
                          price AS Price, currency AS Currency, channel_account_id AS ChannelAccountId;
                """,
                new
                {
                    ListingId = listingId,
                    TenantId = command.TenantId.Value,
                    ChannelId = command.ChannelId.Trim(),
                    ChannelAccountId = accountId,
                    ExternalListingId = command.ExternalListingId.Trim(),
                    ExternalSku = command.ExternalSku.Trim(),
                    command.SkuId,
                    command.PackMultiplier,
                    command.Price,
                    Currency = command.Currency.ToUpperInvariant(),
                    Now = now,
                },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    public Task<ChannelLineResolutionResult> ResolveChannelLinesAsync(
        TenantId tenantId,
        string channelId,
        IReadOnlyList<ExternalOrderLineInput> lines,
        CancellationToken ct = default) =>
        ResolveChannelLinesAsync(tenantId, channelId, "default", lines, ct);

    public async Task<ChannelLineResolutionResult> ResolveChannelLinesAsync(
        TenantId tenantId,
        string channelId,
        string channelAccountId,
        IReadOnlyList<ExternalOrderLineInput> lines,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        ArgumentNullException.ThrowIfNull(lines);
        if (lines.Count == 0)
        {
            return new ChannelLineResolutionResult([], []);
        }

        var normalizedAccount = string.IsNullOrWhiteSpace(channelAccountId) ? "default" : channelAccountId.Trim();
        var externalSkus = lines.Select(l => l.ExternalSku).Distinct(StringComparer.Ordinal).ToArray();

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);

        var mapped = (await conn.QueryAsync<MappedListingRow>(
            new CommandDefinition(
                """
                SELECT l.external_sku AS ExternalSku, l.sku_id AS SkuId, l.pack_multiplier AS PackMultiplier,
                       s.is_bundle AS IsBundle
                FROM catalog_channel_listings l
                INNER JOIN catalog_skus s
                    ON s.tenant_id = l.tenant_id AND s.sku_id = l.sku_id
                WHERE l.tenant_id = @TenantId
                  AND l.channel_id = @ChannelId
                  AND l.channel_account_id = @ChannelAccountId
                  AND l.active = TRUE
                  AND l.external_sku = ANY(@ExternalSkus);
                """,
                new { TenantId = tenantId.Value, ChannelId = channelId, ChannelAccountId = normalizedAccount, ExternalSkus = externalSkus },
                cancellationToken: ct)).ConfigureAwait(false)).ToDictionary(r => r.ExternalSku, StringComparer.Ordinal);

        var bundleSkuIds = mapped.Values.Where(m => m.IsBundle).Select(m => m.SkuId).Distinct().ToArray();

        var bundleComponents = new Dictionary<Guid, List<(Guid ComponentSkuId, long Qty)>>();
        if (bundleSkuIds.Length > 0)
        {
            var rows = await conn.QueryAsync<BundleComponentRow>(
                new CommandDefinition(
                    """
                    SELECT bundle_sku_id AS BundleSkuId, component_sku_id AS ComponentSkuId, quantity AS Quantity
                    FROM catalog_bundle_components
                    WHERE tenant_id = @TenantId
                      AND bundle_sku_id = ANY(@BundleSkuIds);
                    """,
                    new { TenantId = tenantId.Value, BundleSkuIds = bundleSkuIds },
                    cancellationToken: ct)).ConfigureAwait(false);

            foreach (var row in rows)
            {
                if (!bundleComponents.TryGetValue(row.BundleSkuId, out var list))
                {
                    list = [];
                    bundleComponents[row.BundleSkuId] = list;
                }

                list.Add((row.ComponentSkuId, row.Quantity));
            }
        }

        var leafTotals = new Dictionary<Guid, long>();
        var unmapped = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in lines)
        {
            if (!mapped.TryGetValue(line.ExternalSku, out var listing))
            {
                unmapped.Add(line.ExternalSku);
                continue;
            }

            var totalUnits = checked(line.Quantity * listing.PackMultiplier);

            if (listing.IsBundle && bundleComponents.TryGetValue(listing.SkuId, out var parts) && parts.Count > 0)
            {
                foreach (var (componentSkuId, partQty) in parts)
                {
                    leafTotals[componentSkuId] = checked(leafTotals.GetValueOrDefault(componentSkuId) + (totalUnits * partQty));
                }
            }
            else
            {
                leafTotals[listing.SkuId] = checked(leafTotals.GetValueOrDefault(listing.SkuId) + totalUnits);
            }
        }

        var leafLines = leafTotals
            .OrderBy(kv => kv.Key)
            .Select(kv => new ResolvedLeafLine(kv.Key, kv.Value))
            .ToArray();

        return new ChannelLineResolutionResult(leafLines, [.. unmapped.Order(StringComparer.Ordinal)]);
    }

    public async Task<IReadOnlyList<ChannelListingDto>> GetListingsForSkuAsync(
        TenantId tenantId,
        Guid skuId,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ChannelListingDto>(
            new CommandDefinition(
                """
                SELECT listing_id AS ListingId, channel_id AS ChannelId, external_listing_id AS ExternalListingId,
                       external_sku AS ExternalSku, sku_id AS SkuId, pack_multiplier AS PackMultiplier,
                       price AS Price, currency AS Currency, channel_account_id AS ChannelAccountId
                FROM catalog_channel_listings
                WHERE tenant_id = @TenantId
                  AND sku_id = @SkuId
                  AND active = TRUE
                ORDER BY channel_id ASC, channel_account_id ASC, external_listing_id ASC;
                """,
                new { TenantId = tenantId.Value, SkuId = skuId },
                cancellationToken: ct)).ConfigureAwait(false);

        return [.. rows];
    }

    public async Task<ChannelListingDto?> FindListingByExternalIdAsync(
        TenantId tenantId,
        string channelId,
        string channelAccountId,
        string externalListingId,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty || string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(externalListingId))
        {
            return null;
        }

        var normalizedAccount = string.IsNullOrWhiteSpace(channelAccountId) ? "default" : channelAccountId.Trim();
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        return await conn.QuerySingleOrDefaultAsync<ChannelListingDto>(
            new CommandDefinition(
                """
                SELECT listing_id AS ListingId, channel_id AS ChannelId, external_listing_id AS ExternalListingId,
                       external_sku AS ExternalSku, sku_id AS SkuId, pack_multiplier AS PackMultiplier,
                       price AS Price, currency AS Currency, channel_account_id AS ChannelAccountId
                FROM catalog_channel_listings
                WHERE tenant_id = @TenantId
                  AND channel_id = @ChannelId
                  AND channel_account_id = @ChannelAccountId
                  AND external_listing_id = @ExternalListingId
                  AND active = TRUE
                LIMIT 1;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    ChannelId = channelId.Trim(),
                    ChannelAccountId = normalizedAccount,
                    ExternalListingId = externalListingId.Trim(),
                },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SkuDto>> ListSkusAsync(TenantId tenantId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<SkuDto>(
            new CommandDefinition(
                """
                SELECT sku_id AS SkuId, sku_code AS SkuCode, name AS Name, barcode AS Barcode, is_bundle AS IsBundle
                FROM catalog_skus
                WHERE tenant_id = @TenantId
                ORDER BY sku_code ASC;
                """,
                new { TenantId = tenantId.Value },
                cancellationToken: ct)).ConfigureAwait(false);

        return [.. rows];
    }

    public async Task<IReadOnlyDictionary<Guid, SkuDto>> GetSkusByIdsAsync(
        TenantId tenantId,
        IReadOnlyList<Guid> skuIds,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        ArgumentNullException.ThrowIfNull(skuIds);
        var distinct = skuIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (distinct.Length == 0)
        {
            return new Dictionary<Guid, SkuDto>();
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<SkuDto>(
            new CommandDefinition(
                """
                SELECT sku_id AS SkuId, sku_code AS SkuCode, name AS Name, barcode AS Barcode, is_bundle AS IsBundle
                FROM catalog_skus
                WHERE tenant_id = @TenantId
                  AND sku_id = ANY(@SkuIds);
                """,
                new { TenantId = tenantId.Value, SkuIds = distinct },
                cancellationToken: ct)).ConfigureAwait(false);

        return rows.ToDictionary(r => r.SkuId);
    }

    public async Task<ChannelListingImportResult> ImportChannelListingsAsync(
        ImportChannelListingsCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.ChannelId))
        {
            throw new ArgumentException("ChannelId is required.", nameof(command));
        }

        ArgumentNullException.ThrowIfNull(command.Listings);
        if (command.Listings.Count == 0)
        {
            return new ChannelListingImportResult(0, 0, 0, []);
        }

        var channelId = command.ChannelId.Trim();
        var accountId = string.IsNullOrWhiteSpace(command.ChannelAccountId) ? "default" : command.ChannelAccountId.Trim();
        var normalized = new List<ImportedChannelListingInput>(command.Listings.Count);
        var seenSkus = new HashSet<string>(StringComparer.Ordinal);
        var seenListingIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in command.Listings)
        {
            if (string.IsNullOrWhiteSpace(item.ExternalSku) || string.IsNullOrWhiteSpace(item.ExternalListingId))
            {
                continue;
            }

            var sku = item.ExternalSku.Trim();
            var listingId = item.ExternalListingId.Trim();
            if (!seenSkus.Add(sku) || !seenListingIds.Add(listingId))
            {
                continue;
            }

            var currency = !string.IsNullOrWhiteSpace(item.Currency) && item.Currency.Trim().Length == 3
                ? item.Currency.Trim().ToUpperInvariant()
                : "USD";

            normalized.Add(new ImportedChannelListingInput(
                listingId,
                sku,
                string.IsNullOrWhiteSpace(item.Title) ? sku : item.Title.Trim(),
                Math.Max(0m, item.Price),
                currency));
        }

        if (normalized.Count == 0)
        {
            return new ChannelListingImportResult(command.Listings.Count, 0, 0, []);
        }

        var now = timeProvider.GetUtcNow();
        var skuCodes = normalized.Select(n => n.ExternalSku).ToArray();

        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        var existingSkus = (await tx.Connection.QueryAsync<SkuCodeLookupRow>(
            new CommandDefinition(
                """
                SELECT sku_id AS SkuId, sku_code AS SkuCode
                FROM catalog_skus
                WHERE tenant_id = @TenantId
                  AND sku_code = ANY(@SkuCodes);
                """,
                new { TenantId = command.TenantId.Value, SkuCodes = skuCodes },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false))
            .ToDictionary(r => r.SkuCode, r => r.SkuId, StringComparer.Ordinal);

        // Include already-mapped channel listings (e.g. multipacks whose external SKU differs from internal sku_code)
        // so repeated syncs refresh their external listing ID/price instead of flagging them as unmatched.
        var existingMappings = await tx.Connection.QueryAsync<SkuCodeLookupRow>(
            new CommandDefinition(
                """
                SELECT sku_id AS SkuId, external_sku AS SkuCode
                FROM catalog_channel_listings
                WHERE tenant_id = @TenantId
                  AND channel_id = @ChannelId
                  AND channel_account_id = @ChannelAccountId
                  AND external_sku = ANY(@SkuCodes);
                """,
                new { TenantId = command.TenantId.Value, ChannelId = channelId, ChannelAccountId = accountId, SkuCodes = skuCodes },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        foreach (var mapping in existingMappings)
        {
            existingSkus.TryAdd(mapping.SkuCode, mapping.SkuId);
        }

        var createdSkusCount = 0;
        var unmatched = new List<UnmatchedChannelListingDto>();
        var toCreate = new List<ImportedChannelListingInput>();

        foreach (var item in normalized)
        {
            if (existingSkus.ContainsKey(item.ExternalSku))
            {
                continue;
            }

            if (command.CreateMissingSkus)
            {
                toCreate.Add(item);
            }
            else
            {
                unmatched.Add(new UnmatchedChannelListingDto(
                    item.ExternalListingId,
                    item.ExternalSku,
                    item.Title,
                    item.Price,
                    item.Currency));
            }
        }

        if (toCreate.Count > 0)
        {
            var insertedSkus = await tx.Connection.QueryAsync<SkuCodeLookupRow>(
                new CommandDefinition(
                    """
                    INSERT INTO catalog_skus (sku_id, tenant_id, sku_code, name, is_bundle, created_at, updated_at)
                    SELECT s.sku_id, @TenantId, s.sku_code, s.name, FALSE, @Now, @Now
                    FROM unnest(@SkuIds::uuid[], @SkuCodes::text[], @Names::text[]) AS s(sku_id, sku_code, name)
                    ON CONFLICT (tenant_id, sku_code) DO NOTHING
                    RETURNING sku_id AS SkuId, sku_code AS SkuCode;
                    """,
                    new
                    {
                        TenantId = command.TenantId.Value,
                        SkuIds = toCreate.Select(_ => Guid.CreateVersion7()).ToArray(),
                        SkuCodes = toCreate.Select(x => x.ExternalSku).ToArray(),
                        Names = toCreate.Select(x => x.Title).ToArray(),
                        Now = now,
                    },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);

            foreach (var row in insertedSkus)
            {
                existingSkus[row.SkuCode] = row.SkuId;
                createdSkusCount++;
            }
        }

        var toLink = normalized
            .Where(item => existingSkus.ContainsKey(item.ExternalSku))
            .ToArray();

        if (toLink.Length > 0)
        {
            // Preserve any operator-configured sku_id and pack_multiplier on existing mappings;
            // only refresh the external listing ID, price, currency, and active flag.
            await tx.Connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO catalog_channel_listings (
                        listing_id, tenant_id, channel_id, channel_account_id, external_listing_id, external_sku,
                        sku_id, pack_multiplier, price, currency, active, created_at, updated_at
                    )
                    SELECT l.listing_id, @TenantId, @ChannelId, @ChannelAccountId, l.external_listing_id, l.external_sku,
                           l.sku_id, 1, l.price, l.currency, TRUE, @Now, @Now
                    FROM unnest(
                        @ListingIds::uuid[],
                        @ExternalListingIds::text[],
                        @ExternalSkus::text[],
                        @SkuIds::uuid[],
                        @Prices::numeric[],
                        @Currencies::char(3)[]
                    ) AS l(listing_id, external_listing_id, external_sku, sku_id, price, currency)
                    ON CONFLICT (tenant_id, channel_id, channel_account_id, external_sku)
                    DO UPDATE SET
                        external_listing_id = EXCLUDED.external_listing_id,
                        price = EXCLUDED.price,
                        currency = EXCLUDED.currency,
                        active = TRUE,
                        updated_at = @Now;
                    """,
                    new
                    {
                        TenantId = command.TenantId.Value,
                        ChannelId = channelId,
                        ChannelAccountId = accountId,
                        ListingIds = toLink.Select(_ => Guid.CreateVersion7()).ToArray(),
                        ExternalListingIds = toLink.Select(x => x.ExternalListingId).ToArray(),
                        ExternalSkus = toLink.Select(x => x.ExternalSku).ToArray(),
                        SkuIds = toLink.Select(x => existingSkus[x.ExternalSku]).ToArray(),
                        Prices = toLink.Select(x => x.Price).ToArray(),
                        Currencies = toLink.Select(x => x.Currency).ToArray(),
                        Now = now,
                    },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);

        return new ChannelListingImportResult(
            FetchedCount: command.Listings.Count,
            LinkedCount: toLink.Length,
            CreatedSkusCount: createdSkusCount,
            UnmatchedListings: unmatched,
            LinkedListings: toLink.Select(x => new LinkedChannelListingDto(x.ExternalSku, existingSkus[x.ExternalSku])).ToArray());
    }

    private sealed record SkuCodeLookupRow(Guid SkuId, string SkuCode);

    private sealed record MappedListingRow(string ExternalSku, Guid SkuId, long PackMultiplier, bool IsBundle);

    private sealed record BundleComponentRow(Guid BundleSkuId, Guid ComponentSkuId, long Quantity);
}
