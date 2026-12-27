using System.Data.Common;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using OmniHub.Inventory.Contracts;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Inventory.IntegrationTests;

[Collection(InventoryPostgresSuite.Name)]
public sealed class InventoryLedgerIntegrationTests(InventoryPostgresFixture fixture)
{
    [Fact]
    public async Task Receive_Reserve_CommitPick_Updates_Balances_Fifo_CostLayers_Ledger_And_Outbox()
    {
        var (provider, clock, ledger, dbRouter) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();
        var skuId = Guid.CreateVersion7();
        var orderId = Guid.CreateVersion7();

        // Receive 3 @ $10.00, then advance clock and receive 5 @ $15.00
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(
            tenantId, warehouseId, binId, skuId, 3, 10.00m, "USD", "recv-1", BatchNumber: "B1"));

        clock.Advance(TimeSpan.FromHours(1));

        await ledger.ReceiveAsync(new ReceiveInventoryCommand(
            tenantId, warehouseId, binId, skuId, 5, 15.00m, "USD", "recv-2", BatchNumber: "B2"));

        var reserve = await ledger.ReserveAsync(new ReserveInventoryCommand(
            tenantId, orderId, warehouseId, "res-1", [new ReserveLineItem(skuId, 5)]));
        Assert.True(reserve.Succeeded);

        var pick = await ledger.CommitPickAsync(new CommitPickCommand(
            tenantId, orderId, warehouseId, binId, skuId, 5, "pick-1"));
        Assert.False(pick.AlreadyCommitted);

        var balance = await ledger.GetBalanceAsync(tenantId, warehouseId, skuId);
        Assert.NotNull(balance);
        Assert.Equal(3, balance.OnHandQty);
        Assert.Equal(0, balance.ReservedQty);
        Assert.Equal(3, balance.AvailableQty);

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId);

        // Verify FIFO consumed all 3 from $10 layer and 2 from $15 layer
        var pickLedgerCosts = (await conn.QueryAsync<(long OnHandDelta, decimal UnitCost)>(
            """
            SELECT on_hand_delta, unit_cost
            FROM inventory_ledger
            WHERE tenant_id = @TenantId AND sku_id = @SkuId AND movement_type = 'PICK_COMMIT'
            ORDER BY unit_cost ASC;
            """,
            new { TenantId = tenantId.Value, SkuId = skuId })).ToArray();

        Assert.Equal(2, pickLedgerCosts.Length);
        Assert.Equal((-3L, 10.0000m), pickLedgerCosts[0]);
        Assert.Equal((-2L, 15.0000m), pickLedgerCosts[1]);

        // Verify ledger sum reconciliation equals materialized balance (zero drift)
        var sums = await conn.QuerySingleAsync<(long OnHandSum, long ReservedSum)>(
            """
            SELECT COALESCE(SUM(on_hand_delta), 0), COALESCE(SUM(reserved_delta), 0)
            FROM inventory_ledger
            WHERE tenant_id = @TenantId AND warehouse_id = @WarehouseId AND sku_id = @SkuId;
            """,
            new { TenantId = tenantId.Value, WarehouseId = warehouseId, SkuId = skuId });

        Assert.Equal(balance.OnHandQty, sums.OnHandSum);
        Assert.Equal(balance.ReservedQty, sums.ReservedSum);

        // Verify transactional outbox recorded coalesced StockChanged events
        var expectedCoalesceKey = $"stock:{tenantId}:{warehouseId}:{skuId}";
        var outboxCount = await conn.QuerySingleAsync<int>(
            """
            SELECT COUNT(*)
            FROM outbox_events
            WHERE tenant_id = @TenantId
              AND event_type = 'StockChanged'
              AND coalesce_key = @CoalesceKey
              AND published_at IS NULL;
            """,
            new { TenantId = tenantId.Value, CoalesceKey = expectedCoalesceKey });

        Assert.Equal(4, outboxCount); // 2 receives + 1 reserve + 1 pick commit
    }

    [Fact]
    public async Task CommitPick_With_Fefo_Consumes_Earliest_Expiry_First()
    {
        var (provider, clock, ledger, dbRouter) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();
        var skuId = Guid.CreateVersion7();
        var orderId = Guid.CreateVersion7();

        // Received first, expires later
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(
            tenantId, warehouseId, binId, skuId, 4, 12.00m, "EUR", "fefo-recv-1",
            BatchNumber: "LATE-EXP", ExpiryDate: new DateOnly(2026, 12, 31)));

        clock.Advance(TimeSpan.FromDays(1));

        // Received second, expires sooner
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(
            tenantId, warehouseId, binId, skuId, 4, 20.00m, "EUR", "fefo-recv-2",
            BatchNumber: "EARLY-EXP", ExpiryDate: new DateOnly(2026, 7, 1)));

        var reserve = await ledger.ReserveAsync(new ReserveInventoryCommand(
            tenantId, orderId, warehouseId, "fefo-res-1", [new ReserveLineItem(skuId, 3)]));
        Assert.True(reserve.Succeeded);

        var pick = await ledger.CommitPickAsync(new CommitPickCommand(
            tenantId, orderId, warehouseId, binId, skuId, 3, "fefo-pick-1", UseFefo: true));
        Assert.False(pick.AlreadyCommitted);

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId);
        var consumedCost = await conn.QuerySingleAsync<decimal>(
            """
            SELECT unit_cost
            FROM inventory_ledger
            WHERE tenant_id = @TenantId AND sku_id = @SkuId AND movement_type = 'PICK_COMMIT';
            """,
            new { TenantId = tenantId.Value, SkuId = skuId });

        Assert.Equal(20.0000m, consumedCost);
    }

    [Fact]
    public async Task Idempotent_Operations_Do_Not_Duplicate_Or_Throw()
    {
        var (provider, _, ledger, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();
        var skuId = Guid.CreateVersion7();
        var orderId = Guid.CreateVersion7();

        var recv = new ReceiveInventoryCommand(tenantId, warehouseId, binId, skuId, 10, 5.00m, "USD", "dup-recv");
        await ledger.ReceiveAsync(recv);
        await ledger.ReceiveAsync(recv);

        var afterReceive = await ledger.GetBalanceAsync(tenantId, warehouseId, skuId);
        Assert.Equal(10, afterReceive!.OnHandQty);

        await ledger.ReserveAsync(new ReserveInventoryCommand(
            tenantId, orderId, warehouseId, "dup-res", [new ReserveLineItem(skuId, 4)]));

        var firstPick = await ledger.CommitPickAsync(new CommitPickCommand(
            tenantId, orderId, warehouseId, binId, skuId, 2, "dup-pick"));
        var secondPick = await ledger.CommitPickAsync(new CommitPickCommand(
            tenantId, orderId, warehouseId, binId, skuId, 2, "dup-pick"));

        Assert.False(firstPick.AlreadyCommitted);
        Assert.True(secondPick.AlreadyCommitted);

        // Release remaining 2 units, then release again with a new key -> clean no-op (APOSD Ch. 10)
        var firstRelease = await ledger.ReleaseAsync(new ReleaseReservationCommand(tenantId, orderId, "rel-1"));
        var secondRelease = await ledger.ReleaseAsync(new ReleaseReservationCommand(tenantId, orderId, "rel-2"));

        Assert.False(firstRelease.AlreadyReleased);
        Assert.True(secondRelease.AlreadyReleased);

        var finalBalance = await ledger.GetBalanceAsync(tenantId, warehouseId, skuId);
        Assert.Equal(8, finalBalance!.OnHandQty);
        Assert.Equal(0, finalBalance.ReservedQty);
        Assert.Equal(8, finalBalance.AvailableQty);
    }

    [Fact]
    public async Task Concurrent_Reservations_On_Hot_Sku_Never_Oversell()
    {
        var (provider, _, ledger, dbRouter) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();
        var skuId = Guid.CreateVersion7();

        await ledger.ReceiveAsync(new ReceiveInventoryCommand(
            tenantId, warehouseId, binId, skuId, 5, 10.00m, "USD", "hot-recv"));

        var tasks = Enumerable.Range(0, 20).Select(async i =>
        {
            await using var scope = provider.CreateAsyncScope();
            var scopedLedger = scope.ServiceProvider.GetRequiredService<IInventoryLedger>();
            return await scopedLedger.ReserveAsync(new ReserveInventoryCommand(
                tenantId,
                Guid.CreateVersion7(),
                warehouseId,
                $"hot-res-{i}",
                [new ReserveLineItem(skuId, 1)]));
        });

        var results = await Task.WhenAll(tasks);

        Assert.Equal(5, results.Count(r => r.Succeeded));
        Assert.Equal(15, results.Count(r => !r.Succeeded));

        var balance = await ledger.GetBalanceAsync(tenantId, warehouseId, skuId);
        Assert.Equal(5, balance!.OnHandQty);
        Assert.Equal(5, balance.ReservedQty);
        Assert.Equal(0, balance.AvailableQty);

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId);
        var reservedSum = await conn.QuerySingleAsync<long>(
            "SELECT COALESCE(SUM(reserved_delta), 0) FROM inventory_ledger WHERE tenant_id = @TenantId AND sku_id = @SkuId;",
            new { TenantId = tenantId.Value, SkuId = skuId });
        Assert.Equal(5, reservedSum);
    }

    [Fact]
    public async Task Concurrent_Opposite_Order_MultiSku_Reservations_Never_Deadlock()
    {
        var (provider, _, ledger, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();
        var skuA = Guid.CreateVersion7();
        var skuB = Guid.CreateVersion7();

        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, skuA, 100, 5.00m, "USD", "dl-recv-a"));
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, skuB, 100, 5.00m, "USD", "dl-recv-b"));

        var tasks = Enumerable.Range(0, 20).Select(async i =>
        {
            await using var scope = provider.CreateAsyncScope();
            var scopedLedger = scope.ServiceProvider.GetRequiredService<IInventoryLedger>();

            ReserveLineItem[] lines = i % 2 == 0
                ? [new ReserveLineItem(skuA, 1), new ReserveLineItem(skuB, 1)]
                : [new ReserveLineItem(skuB, 1), new ReserveLineItem(skuA, 1)];

            return await scopedLedger.ReserveAsync(new ReserveInventoryCommand(
                tenantId,
                Guid.CreateVersion7(),
                warehouseId,
                $"dl-res-{i}",
                lines));
        });

        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.True(r.Succeeded));

        var balA = await ledger.GetBalanceAsync(tenantId, warehouseId, skuA);
        var balB = await ledger.GetBalanceAsync(tenantId, warehouseId, skuB);
        Assert.Equal(20, balA!.ReservedQty);
        Assert.Equal(20, balB!.ReservedQty);
    }

    [Fact]
    public async Task Tenant_Isolation_Prevents_Cross_Tenant_Visibility_Or_Mutation()
    {
        var (provider, _, ledger, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var sharedWarehouseId = Guid.CreateVersion7();
        var sharedBinId = Guid.CreateVersion7();
        var sharedSkuId = Guid.CreateVersion7();

        await ledger.ReceiveAsync(new ReceiveInventoryCommand(
            tenantA, sharedWarehouseId, sharedBinId, sharedSkuId, 10, 9.99m, "USD", "iso-recv-a"));

        var tenantBBalance = await ledger.GetBalanceAsync(tenantB, sharedWarehouseId, sharedSkuId);
        Assert.Null(tenantBBalance);

        var crossTenantReserve = await ledger.ReserveAsync(new ReserveInventoryCommand(
            tenantB, Guid.CreateVersion7(), sharedWarehouseId, "iso-res-b", [new ReserveLineItem(sharedSkuId, 1)]));
        Assert.False(crossTenantReserve.Succeeded);

        var tenantABalance = await ledger.GetBalanceAsync(tenantA, sharedWarehouseId, sharedSkuId);
        Assert.Equal(10, tenantABalance!.AvailableQty);
    }

    [Fact]
    public async Task Inventory_Ledger_Immutability_Trigger_Rejects_Update_And_Delete()
    {
        var (provider, _, ledger, dbRouter) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();
        var skuId = Guid.CreateVersion7();

        await ledger.ReceiveAsync(new ReceiveInventoryCommand(
            tenantId, warehouseId, binId, skuId, 5, 10.00m, "USD", "imm-recv"));

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId);

        var updateEx = await Assert.ThrowsAnyAsync<DbException>(() =>
            conn.ExecuteAsync(
                "UPDATE inventory_ledger SET on_hand_delta = 99 WHERE tenant_id = @TenantId;",
                new { TenantId = tenantId.Value }));
        Assert.Contains("append-only", updateEx.Message, StringComparison.OrdinalIgnoreCase);

        var deleteEx = await Assert.ThrowsAnyAsync<DbException>(() =>
            conn.ExecuteAsync(
                "DELETE FROM inventory_ledger WHERE tenant_id = @TenantId;",
                new { TenantId = tenantId.Value }));
        Assert.Contains("append-only", deleteEx.Message, StringComparison.OrdinalIgnoreCase);
    }
}
