using Microsoft.Extensions.DependencyInjection;
using OmniHub.Automation.Contracts;
using OmniHub.Catalog.Contracts;
using OmniHub.Inventory.Contracts;
using OmniHub.Invoicing.Contracts;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Inventory.IntegrationTests;

[Collection(InventoryPostgresSuite.Name)]
public sealed class Phase4FeaturesIntegrationTests(InventoryPostgresFixture fixture)
{
    [Fact]
    public async Task Returns_Restock_Sellable_And_Quarantine_Damaged_Idempotently()
    {
        var (provider, _, ledger, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();
        var skuId = Guid.CreateVersion7();
        var orderId = Guid.CreateVersion7();

        var sellable = await ledger.RestockReturnAsync(new RestockReturnCommand(
            tenantId, orderId, warehouseId, binId, skuId, 3, 12.00m, "EUR", ReturnCondition.Sellable, "rma-1"));
        Assert.False(sellable.AlreadyProcessed);
        Assert.True(sellable.RestockedToSellable);

        var duplicate = await ledger.RestockReturnAsync(new RestockReturnCommand(
            tenantId, orderId, warehouseId, binId, skuId, 3, 12.00m, "EUR", ReturnCondition.Sellable, "rma-1"));
        Assert.True(duplicate.AlreadyProcessed);

        var damaged = await ledger.RestockReturnAsync(new RestockReturnCommand(
            tenantId, orderId, warehouseId, binId, skuId, 2, 12.00m, "EUR", ReturnCondition.Damaged, "rma-2"));
        Assert.False(damaged.AlreadyProcessed);
        Assert.False(damaged.RestockedToSellable);

        var balance = await ledger.GetBalanceAsync(tenantId, warehouseId, skuId);
        Assert.Equal(3, balance!.OnHandQty);
        Assert.Equal(3, balance.AvailableQty);
    }

    [Fact]
    public async Task Bulk_Fulfillment_Generates_Aggregated_Batch_Pick_List_And_Bulk_Updates_Status()
    {
        var (provider, _, ledger, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var catalog = provider.GetRequiredService<ICatalogService>();
        var orders = provider.GetRequiredService<IOrderIntake>();

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();

        var skuA = await catalog.UpsertSkuAsync(new UpsertSkuCommand(tenantId, "TEE-M", "Medium Tee"));
        var skuB = await catalog.UpsertSkuAsync(new UpsertSkuCommand(tenantId, "HAT-S", "Small Hat"));

        await catalog.UpsertChannelListingAsync(new UpsertChannelListingCommand(tenantId, "vendure", "V-1", "V-TEE", skuA.SkuId));
        await catalog.UpsertChannelListingAsync(new UpsertChannelListingCommand(tenantId, "vendure", "V-2", "V-HAT", skuB.SkuId));

        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, skuA.SkuId, 20, 5.00m, "USD", "b-a"));
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, skuB.SkuId, 20, 4.00m, "USD", "b-b"));

        var o1 = await orders.IngestAsync(new IngestOrderCommand(
            tenantId, "vendure", "V-ORD-1", warehouseId,
            [new IngestOrderLine("V-TEE", 2, 15.00m, "USD"), new IngestOrderLine("V-HAT", 1, 10.00m, "USD")]));

        var o2 = await orders.IngestAsync(new IngestOrderCommand(
            tenantId, "vendure", "V-ORD-2", warehouseId,
            [new IngestOrderLine("V-TEE", 3, 15.00m, "USD")]));

        var pickList = await orders.GenerateBatchPickListAsync(tenantId, [o1.OrderId, o2.OrderId]);
        Assert.Equal(2, pickList.Items.Count);

        var teeLine = Assert.Single(pickList.Items, i => i.SkuId == skuA.SkuId);
        Assert.Equal(5, teeLine.TotalRemainingQty);
        Assert.Equal(2, teeLine.OrderCount);

        // Raw bulk overwrite to PACKED must be rejected to prevent silent ledger drift
        await Assert.ThrowsAsync<ArgumentException>(() =>
            orders.BulkUpdateStatusAsync(tenantId, [o1.OrderId, o2.OrderId], "PACKED"));

        // Bulk CANCELLED is allowed and releases reservations cleanly
        var updatedCount = await orders.BulkUpdateStatusAsync(tenantId, [o1.OrderId, o2.OrderId], "CANCELLED");
        Assert.Equal(2, updatedCount);
    }

    [Fact]
    public async Task Automation_Evaluates_Rules_Logs_Timeline_And_Enforces_HopCap()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var automation = provider.GetRequiredService<IAutomationEngine>();
        var tenantId = TenantId.New();
        var orderId = Guid.CreateVersion7();

        await automation.UpsertCustomStatusAsync(new UpsertCustomStatusCommand(tenantId, "TO_PICK", "To Pick", "#0ea5e9", 1));
        var statuses = await automation.ListCustomStatusesAsync(tenantId);
        Assert.Single(statuses);

        await automation.CreateRuleAsync(new CreateAutomationRuleCommand(
            tenantId, "Auto-Route Vendure", "OrderReserved", "MoveStatus", "TO_PICK", ConditionChannelId: "vendure"));

        var eval = await automation.EvaluateTriggerAsync(
            new AutomationTriggerEvent(tenantId, orderId, "OrderReserved", "vendure", HopCount: 0));
        Assert.False(eval.HaltedByHopCap);
        var action = Assert.Single(eval.Actions);
        Assert.Equal("TO_PICK", action.ActionTarget);
        Assert.Equal(1, action.NextHopCount);

        // HopCount >= 5 must halt cleanly and record BLOCKED_HOP_CAP
        var halted = await automation.EvaluateTriggerAsync(
            new AutomationTriggerEvent(tenantId, orderId, "OrderReserved", "vendure", HopCount: 5));
        Assert.True(halted.HaltedByHopCap);
        Assert.Empty(halted.Actions);

        var log = await automation.GetOrderExecutionLogAsync(tenantId, orderId);
        Assert.Equal(2, log.Count);
        Assert.Contains(log, l => l.Outcome == "EXECUTED");
        Assert.Contains(log, l => l.Outcome == "BLOCKED_HOP_CAP");
    }

    [Fact]
    public async Task Invoicing_Produces_GapFree_PerTenant_Sequential_Numbers_Under_Concurrency()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        var tasks = Enumerable.Range(0, 15).Select(async i =>
        {
            await using var scope = provider.CreateAsyncScope();
            var invoicing = scope.ServiceProvider.GetRequiredService<IInvoicingService>();
            return await invoicing.IssueInvoiceAsync(new IssueInvoiceCommand(
                tenantA, Guid.CreateVersion7(), "INV", 100.00m, 0.23m, "PLN", $"inv-a-{i}"));
        });

        var issuedA = await Task.WhenAll(tasks);
        var sequences = issuedA.Select(x => x.SequenceNumber).Order().ToArray();
        Assert.Equal(Enumerable.Range(1, 15).Select(x => (long)x).ToArray(), sequences);
        Assert.All(issuedA, inv =>
        {
            Assert.Equal(23.0000m, inv.VatTotal);
            Assert.Equal(123.0000m, inv.GrossTotal);
        });

        // Idempotent replay returns exact same invoice without burning a sequence number
        var invoicingSvc = provider.GetRequiredService<IInvoicingService>();
        var replay = await invoicingSvc.IssueInvoiceAsync(new IssueInvoiceCommand(
            tenantA, Guid.CreateVersion7(), "INV", 100.00m, 0.23m, "PLN", "inv-a-0"));
        Assert.Equal(issuedA[0].InvoiceNumber, replay.InvoiceNumber);

        // Tenant B gets its own independent sequence starting at 1
        var tenantBInv = await invoicingSvc.IssueInvoiceAsync(new IssueInvoiceCommand(
            tenantB, Guid.CreateVersion7(), "INV", 50.00m, 0.19m, "EUR", "inv-b-0"));
        Assert.Equal(1, tenantBInv.SequenceNumber);
        Assert.Equal("INV/2026/000001", tenantBInv.InvoiceNumber);
    }
}
