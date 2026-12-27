using Microsoft.Extensions.DependencyInjection;
using OmniHub.Catalog.Contracts;
using OmniHub.ControlPlane.Contracts;
using OmniHub.Inventory.Contracts;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Inventory.IntegrationTests;

[Collection(InventoryPostgresSuite.Name)]
public sealed class OrderCatalogControlPlaneTests(InventoryPostgresFixture fixture)
{
    [Fact]
    public async Task ControlPlane_Creates_And_Resolves_Tenant_And_Rejects_Reserved_Slugs()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var directory = provider.GetRequiredService<ITenantDirectory>();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            directory.CreateTenantAsync(new CreateTenantCommand("app", "Reserved App")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            directory.CreateTenantAsync(new CreateTenantCommand("webhooks", "Reserved Webhooks")));

        var slug = $"acme-{Guid.NewGuid():N}"[..16];
        var created = await directory.CreateTenantAsync(new CreateTenantCommand(slug, "Acme Commerce"));

        Assert.False(created.TenantId.IsEmpty);
        Assert.Equal(slug, created.Slug);
        Assert.Equal("shared-1", created.CellId);

        var found = await directory.FindBySlugAsync(slug);
        Assert.NotNull(found);
        Assert.Equal(created.TenantId, found.TenantId);
    }

    [Fact]
    public async Task Order_Intake_Expands_Bundles_Reserves_Picks_And_Ships_EndToEnd()
    {
        var (provider, _, ledger, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var catalog = provider.GetRequiredService<ICatalogService>();
        var orders = provider.GetRequiredService<IOrderIntake>();

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();

        var skuA = await catalog.UpsertSkuAsync(new UpsertSkuCommand(tenantId, "MUG-RED", "Red Mug", "5900001"));
        var skuB = await catalog.UpsertSkuAsync(new UpsertSkuCommand(tenantId, "COASTER", "Cork Coaster", "5900002"));
        var bundle = await catalog.UpsertSkuAsync(new UpsertSkuCommand(tenantId, "GIFT-SET", "Mug + 2 Coasters", IsBundle: true));

        await catalog.SetBundleComponentsAsync(tenantId, bundle.SkuId,
        [
            new BundleComponentInput(skuA.SkuId, 1),
            new BundleComponentInput(skuB.SkuId, 2),
        ]);

        // Map channel offer with pack_multiplier = 2 (each marketplace unit = 2 gift sets = 2 mugs + 4 coasters)
        await catalog.UpsertChannelListingAsync(new UpsertChannelListingCommand(
            tenantId, "allegro", "OFFER-99", "ALG-GIFT-2PK", bundle.SkuId, PackMultiplier: 2, Price: 49.99m, Currency: "PLN"));

        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, skuA.SkuId, 10, 4.00m, "PLN", "r-a"));
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, skuB.SkuId, 10, 1.00m, "PLN", "r-b"));

        var cmd = new IngestOrderCommand(
            tenantId, "allegro", "ALG-ORD-1001", warehouseId,
            [new IngestOrderLine("ALG-GIFT-2PK", 1, 49.99m, "PLN")]);

        var first = await orders.IngestAsync(cmd);
        Assert.False(first.AlreadyIngested);
        Assert.Equal("RESERVED", first.Status);

        // Idempotent duplicate webhook/poller ingestion
        var duplicate = await orders.IngestAsync(cmd);
        Assert.True(duplicate.AlreadyIngested);
        Assert.Equal(first.OrderId, duplicate.OrderId);

        var balA = await ledger.GetBalanceAsync(tenantId, warehouseId, skuA.SkuId);
        var balB = await ledger.GetBalanceAsync(tenantId, warehouseId, skuB.SkuId);
        Assert.Equal(2, balA!.ReservedQty);
        Assert.Equal(4, balB!.ReservedQty);

        // Pick both leaf SKUs -> order becomes PACKED
        var pickA = await orders.CommitPickLineAsync(new CommitOrderPickCommand(
            tenantId, first.OrderId, binId, skuA.SkuId, 2, "pick-a"));
        Assert.Equal("RESERVED", pickA.OrderStatus);

        var pickB = await orders.CommitPickLineAsync(new CommitOrderPickCommand(
            tenantId, first.OrderId, binId, skuB.SkuId, 4, "pick-b"));
        Assert.Equal("PACKED", pickB.OrderStatus);

        await orders.AttachShipmentAsync(tenantId, first.OrderId, "inpost", "INPOST-123456789");

        var detail = await orders.GetOrderAsync(tenantId, first.OrderId);
        Assert.NotNull(detail);
        Assert.Equal("SHIPPED", detail.Status);
        Assert.Equal("INPOST-123456789", detail.TrackingNumber);
    }

    [Fact]
    public async Task Order_Intake_Never_Drops_Unmapped_Or_Backordered_Orders_And_Cancel_Releases_Stock()
    {
        var (provider, _, ledger, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var catalog = provider.GetRequiredService<ICatalogService>();
        var orders = provider.GetRequiredService<IOrderIntake>();

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();

        // 1. Unmapped SKU -> UNMAPPED (never dropped)
        var unmapped = await orders.IngestAsync(new IngestOrderCommand(
            tenantId, "shopify", "SHP-1", warehouseId,
            [new IngestOrderLine("UNKNOWN-SKU", 1, 19.99m, "USD")]));
        Assert.Equal("UNMAPPED", unmapped.Status);
        Assert.Contains("UNKNOWN-SKU", unmapped.StatusReason, StringComparison.Ordinal);

        // 2. Mapped SKU with insufficient stock -> BACKORDERED
        var sku = await catalog.UpsertSkuAsync(new UpsertSkuCommand(tenantId, "CAP-BLK", "Black Cap"));
        await catalog.UpsertChannelListingAsync(new UpsertChannelListingCommand(
            tenantId, "shopify", "SHP-LIST-1", "SHP-CAP", sku.SkuId, 1, 25.00m, "USD"));
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, sku.SkuId, 2, 5.00m, "USD", "r-cap"));

        var backordered = await orders.IngestAsync(new IngestOrderCommand(
            tenantId, "shopify", "SHP-2", warehouseId,
            [new IngestOrderLine("SHP-CAP", 5, 25.00m, "USD")]));
        Assert.Equal("BACKORDERED", backordered.Status);

        // 3. Valid order -> RESERVED, then CANCELLED releases stock back to available
        var reserved = await orders.IngestAsync(new IngestOrderCommand(
            tenantId, "shopify", "SHP-3", warehouseId,
            [new IngestOrderLine("SHP-CAP", 2, 25.00m, "USD")]));
        Assert.Equal("RESERVED", reserved.Status);
        Assert.Equal(0, (await ledger.GetBalanceAsync(tenantId, warehouseId, sku.SkuId))!.AvailableQty);

        await orders.CancelAsync(tenantId, reserved.OrderId, "cancel-shp-3");

        Assert.Equal(2, (await ledger.GetBalanceAsync(tenantId, warehouseId, sku.SkuId))!.AvailableQty);
        Assert.Equal("CANCELLED", (await orders.GetOrderAsync(tenantId, reserved.OrderId))!.Status);

        // 4. Map the previously UNMAPPED SKU, receive stock, and retry allocation -> UNMAPPED becomes RESERVED
        var mappedSku = await catalog.UpsertSkuAsync(new UpsertSkuCommand(tenantId, "MUG-NEW", "New Mug"));
        await catalog.UpsertChannelListingAsync(new UpsertChannelListingCommand(
            tenantId, "shopify", "SHP-LIST-NEW", "UNKNOWN-SKU", mappedSku.SkuId, 1, 19.99m, "USD"));
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, mappedSku.SkuId, 4, 3.00m, "USD", "r-new"));

        var retriedUnmapped = await orders.RetryAllocationAsync(tenantId, unmapped.OrderId);
        Assert.NotNull(retriedUnmapped);
        Assert.Equal("RESERVED", retriedUnmapped.Status);
        Assert.False(retriedUnmapped.AlreadyAllocated);
        Assert.Equal(1, (await ledger.GetBalanceAsync(tenantId, warehouseId, mappedSku.SkuId))!.ReservedQty);

        // Idempotent second retry on already-RESERVED order does not double-reserve
        var secondRetry = await orders.RetryAllocationAsync(tenantId, unmapped.OrderId);
        Assert.True(secondRetry!.AlreadyAllocated);
        Assert.Equal(1, (await ledger.GetBalanceAsync(tenantId, warehouseId, mappedSku.SkuId))!.ReservedQty);

        // 5. Replenish stock for BACKORDERED order (needs 5, had 2) and retry allocation -> BACKORDERED becomes RESERVED
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, sku.SkuId, 10, 5.00m, "USD", "r-cap-2"));
        var retriedBackordered = await orders.RetryAllocationAsync(tenantId, backordered.OrderId);
        Assert.NotNull(retriedBackordered);
        Assert.Equal("RESERVED", retriedBackordered.Status);
        Assert.Equal(5, (await ledger.GetBalanceAsync(tenantId, warehouseId, sku.SkuId))!.ReservedQty);
    }

    [Fact]
    public async Task Catalog_ImportChannelListings_AutoLinks_Preserves_PackMultiplier_And_Supports_CreateMissingSkus()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var catalog = provider.GetRequiredService<ICatalogService>();
        var tenantId = TenantId.New();

        var beans = await catalog.UpsertSkuAsync(new UpsertSkuCommand(tenantId, "BEANS-250G", "Espresso Beans 250g"));
        // Operator previously configured a 6-pack mapping with custom external SKU
        await catalog.UpsertChannelListingAsync(new UpsertChannelListingCommand(
            tenantId, "shopify", "OLD-ID-6PK", "COFFEE-6PK", beans.SkuId, PackMultiplier: 6, Price: 50.00m, Currency: "USD"));

        // 1. Strict sync (CreateMissingSkus = false):
        //    - BEANS-250G matches existing internal SKU -> auto-linked
        //    - COFFEE-6PK matches existing multipack mapping -> refreshed without clobbering PackMultiplier=6
        //    - NEW-GRINDER has no match -> returned as unmatched
        var strictResult = await catalog.ImportChannelListingsAsync(new ImportChannelListingsCommand(
            tenantId,
            "shopify",
            [
                new ImportedChannelListingInput("49001", "BEANS-250G", "Espresso Beans 250g", 12.00m, "USD"),
                new ImportedChannelListingInput("49006", "COFFEE-6PK", "Espresso Beans 6-Pack", 64.00m, "USD"),
                new ImportedChannelListingInput("49099", "NEW-GRINDER", "Hand Grinder", 45.00m, "USD"),
            ],
            CreateMissingSkus: false));

        Assert.Equal(3, strictResult.FetchedCount);
        Assert.Equal(2, strictResult.LinkedCount);
        Assert.Equal(0, strictResult.CreatedSkusCount);
        var unmatched = Assert.Single(strictResult.UnmatchedListings);
        Assert.Equal("NEW-GRINDER", unmatched.ExternalSku);
        Assert.Equal("49099", unmatched.ExternalListingId);

        var listingsForBeans = await catalog.GetListingsForSkuAsync(tenantId, beans.SkuId);
        var sixPack = Assert.Single(listingsForBeans, l => l.ExternalSku == "COFFEE-6PK");
        Assert.Equal("49006", sixPack.ExternalListingId);
        Assert.Equal(6, sixPack.PackMultiplier);
        Assert.Equal(64.00m, sixPack.Price);

        // 2. Bootstrap sync (CreateMissingSkus = true): creates NEW-GRINDER SKU and links it
        var bootstrapResult = await catalog.ImportChannelListingsAsync(new ImportChannelListingsCommand(
            tenantId,
            "shopify",
            [new ImportedChannelListingInput("49099", "NEW-GRINDER", "Hand Grinder", 45.00m, "USD")],
            CreateMissingSkus: true));

        Assert.Equal(1, bootstrapResult.CreatedSkusCount);
        Assert.Equal(1, bootstrapResult.LinkedCount);
        Assert.Empty(bootstrapResult.UnmatchedListings);

        var resolved = await catalog.ResolveChannelLinesAsync(
            tenantId, "shopify", [new ExternalOrderLineInput("NEW-GRINDER", 2)]);
        Assert.False(resolved.HasUnmapped);
        Assert.Equal(2, Assert.Single(resolved.LeafLines).Quantity);
    }
}
