using System.Data.Common;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OmniHub.Automation.Contracts;
using OmniHub.Automation.Module;
using OmniHub.Catalog.Module;
using OmniHub.ControlPlane.Contracts;
using OmniHub.ControlPlane.Module;
using OmniHub.Integrations.Module;
using OmniHub.Inventory.Contracts;
using OmniHub.Inventory.Module;
using OmniHub.Invoicing.Module;
using OmniHub.Orders.Contracts;
using OmniHub.Orders.Module;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;
using OmniHub.Shipping.Contracts;
using OmniHub.Shipping.Module;
using Xunit;

namespace OmniHub.Inventory.IntegrationTests;

[Collection(InventoryPostgresSuite.Name)]
public sealed class AiOperabilityIntegrationTests(InventoryPostgresFixture fixture)
{
    [Fact]
    public async Task InventoryLedger_And_Outbox_Persist_Delegated_Agent_Provenance_And_Keep_Immutability()
    {
        var agentId = Guid.CreateVersion7();
        var delegatingUserId = Guid.CreateVersion7();
        const string correlationId = "corr-agent-inventory-001";
        const string causationId = "evt-cause-001";

        var opContext = new StubOperationContext(
            new ActorIdentity(ActorType.Agent, agentId, delegatingUserId, "Auto-reconcile carrier RMA"),
            correlationId,
            causationId);

        await using var provider = BuildProviderWithOperationContext(opContext);
        var ledger = provider.GetRequiredService<IInventoryLedger>();
        var outbox = provider.GetRequiredService<IOutboxRelayStore>();
        var dbRouter = provider.GetRequiredService<ITenantDbRouter>();

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();
        var skuId = Guid.CreateVersion7();
        var orderId = Guid.CreateVersion7();

        await ledger.ReceiveAsync(new ReceiveInventoryCommand(
            tenantId, warehouseId, binId, skuId, 10, 12.50m, "RON", "recv-agent-1"));

        var res = await ledger.ReserveAsync(new ReserveInventoryCommand(
            tenantId, orderId, warehouseId, "res-agent-1", [new ReserveLineItem(skuId, 3)]));
        Assert.True(res.Succeeded);

        await ledger.AdjustAsync(new AdjustInventoryCommand(
            tenantId, warehouseId, skuId, -1, "Damaged corner shpat_secret_12345678", "adj-agent-1"));

        var orderLedger = await ledger.ListLedgerEntriesAsync(tenantId, skuId: null, limit: 20, referenceId: orderId);
        var reserveEntry = Assert.Single(orderLedger);
        Assert.Equal("RESERVE", reserveEntry.MovementType);
        Assert.Equal(ActorTypes.Agent, reserveEntry.ActorType);
        Assert.Equal(agentId, reserveEntry.ActorId);
        Assert.Equal(delegatingUserId, reserveEntry.OnBehalfOfUserId);
        Assert.Equal(correlationId, reserveEntry.CorrelationId);
        Assert.Equal("Auto-reconcile carrier RMA", reserveEntry.ReasonRef);

        var allSkuLedger = await ledger.ListLedgerEntriesAsync(tenantId, skuId: skuId, limit: 20);
        var adjustEntry = Assert.Single(allSkuLedger, e => e.MovementType == "ADJUST");
        Assert.Equal(ActorTypes.Agent, adjustEntry.ActorType);
        Assert.NotNull(adjustEntry.ReasonRef);
        Assert.Contains("Damaged corner", adjustEntry.ReasonRef, StringComparison.Ordinal);
        Assert.DoesNotContain("shpat_secret_", adjustEntry.ReasonRef, StringComparison.Ordinal);

        var unpublished = await outbox.FetchUnpublishedAsync("shared-1", batchSize: 500);
        var tenantEvents = unpublished.Where(e => e.TenantId == tenantId).ToArray();
        Assert.Equal(3, tenantEvents.Length);
        Assert.All(tenantEvents, evt =>
        {
            Assert.Equal(ActorTypes.Agent, evt.ActorType);
            Assert.Equal(agentId, evt.ActorId);
            Assert.Equal(correlationId, evt.CorrelationId);
            Assert.Equal(causationId, evt.CausationId);
        });

        // Verify negative adjustment exceeding available unreserved stock throws non-retryable DomainOperationException (409),
        // NOT a raw PostgreSQL CHECK violation (500 INTERNAL_ERROR), and long.MinValue is rejected cleanly.
        var conflict = await Assert.ThrowsAsync<DomainOperationException>(() =>
            ledger.AdjustAsync(new AdjustInventoryCommand(
                tenantId, warehouseId, skuId, -100, "Over-adjustment", "adj-agent-over")));
        Assert.Equal(409, conflict.SuggestedHttpStatus);
        Assert.Equal(OmniHubErrorCodes.Conflict, conflict.ErrorCode);
        Assert.False(conflict.Retryable);
        Assert.Equal("release_reservations_or_reduce_delta", conflict.SuggestedAction);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            ledger.AdjustAsync(new AdjustInventoryCommand(
                tenantId, warehouseId, skuId, long.MinValue, "MinValue", "adj-agent-min")));

        // Verify append-only immutability trigger remains active after ADR-007 migration.
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId);
        await Assert.ThrowsAnyAsync<DbException>(() =>
            conn.ExecuteAsync("UPDATE inventory_ledger SET actor_type = 'HUMAN' WHERE tenant_id = @TenantId;", new { TenantId = tenantId.Value }));
    }

    [Fact]
    public async Task AutomationLog_And_ControlPlane_AuditLog_Persist_Actor_Provenance_And_CorrelationId()
    {
        var agentId = Guid.CreateVersion7();
        var delegatingAdminId = Guid.CreateVersion7();
        const string correlationId = "corr-agent-audit-002";
        const string causationId = "evt-order-paid-42";

        var opContext = new StubOperationContext(
            new ActorIdentity(ActorType.Agent, agentId, delegatingAdminId),
            correlationId,
            causationId);

        await using var provider = BuildProviderWithOperationContext(opContext);
        var automation = provider.GetRequiredService<IAutomationEngine>();
        var directory = provider.GetRequiredService<ITenantDirectory>();
        var identity = provider.GetRequiredService<IIdentityService>();
        var dbRouter = provider.GetRequiredService<ITenantDbRouter>();

        var slug = $"prov-{Guid.NewGuid():N}"[..14];
        var tenant = await directory.CreateTenantAsync(new CreateTenantCommand(slug, "Provenance Corp"));

        await automation.CreateRuleAsync(new CreateAutomationRuleCommand(
            tenant.TenantId, "Auto-Tag VIP", "ORDER_PAID", "SET_STATUS", "VIP"));

        var orderId = Guid.CreateVersion7();
        var eval = await automation.EvaluateTriggerAsync(new AutomationTriggerEvent(
            tenant.TenantId, orderId, "ORDER_PAID", "shopify", HopCount: 0));
        Assert.Single(eval.Actions);

        var logs = await automation.GetOrderExecutionLogAsync(tenant.TenantId, orderId);
        var entry = Assert.Single(logs);
        Assert.Equal(ActorTypes.Agent, entry.ActorType);
        Assert.Equal(agentId, entry.ActorId);
        Assert.Equal(correlationId, entry.CorrelationId);
        Assert.Equal(causationId, entry.CausationId);

        var email = $"ops@{slug}.test";
        await identity.ProvisionMemberAsync(new ProvisionMemberCommand(
            tenant.TenantId, email, "Ops", "StrongPass!2026", TenantRoles.Operator));

        await using var cpConn = await dbRouter.OpenControlPlaneConnectionAsync();
        var auditRow = await cpConn.QuerySingleAsync<(string ActorType, Guid? ActorUserId, Guid? OnBehalfOfUserId, string? CorrelationId)>(
            """
            SELECT actor_type, actor_user_id, on_behalf_of_user_id, correlation_id
            FROM control_plane.security_audit_log
            WHERE tenant_id = @TenantId AND event_type = 'RBAC_MEMBER_PROVISIONED'
            ORDER BY created_at DESC
            LIMIT 1;
            """,
            new { TenantId = tenant.TenantId.Value });

        Assert.Equal(ActorTypes.Agent, auditRow.ActorType);
        Assert.Equal(agentId, auditRow.ActorUserId);
        Assert.Equal(delegatingAdminId, auditRow.OnBehalfOfUserId);
        Assert.Equal(correlationId, auditRow.CorrelationId);
    }

    [Fact]
    public async Task Orders_And_Shipments_Expose_Deterministic_AllowedActions_And_Sanitize_Carrier_Errors()
    {
        var (provider, _, ledger, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var orders = provider.GetRequiredService<IOrderIntake>();
        var catalog = provider.GetRequiredService<OmniHub.Catalog.Contracts.ICatalogService>();
        var shipping = provider.GetRequiredService<IShippingService>();
        var workerStore = provider.GetRequiredService<IShipmentWorkerStore>();

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();

        // 1. Unmapped order exposes map_sku_listings + retry_allocation affordances.
        var unmapped = await orders.IngestAsync(new IngestOrderCommand(
            tenantId, "shopify", "EXT-AFF-1", warehouseId, [new IngestOrderLine("EXT-MISSING", 1, 50m, "RON")]));
        Assert.Equal("UNMAPPED", unmapped.Status);

        var unmappedDetail = await orders.GetOrderAsync(tenantId, unmapped.OrderId);
        Assert.NotNull(unmappedDetail?.AllowedActions);
        Assert.Contains(unmappedDetail.AllowedActions, a => a.Action == "map_sku_listings");
        Assert.Contains(unmappedDetail.AllowedActions, a => a.Action == "retry_allocation");

        // 2. Map + receive + retry -> RESERVED -> create shipment -> mark RECONCILING -> blocked affordance + secret redaction.
        var sku = await catalog.UpsertSkuAsync(new OmniHub.Catalog.Contracts.UpsertSkuCommand(tenantId, "SKU-AFF-1", "Coffee"));
        await catalog.UpsertChannelListingAsync(new OmniHub.Catalog.Contracts.UpsertChannelListingCommand(
            tenantId, "shopify", "list-aff-1", "EXT-MISSING", sku.SkuId, 1, 50m, "RON"));
        await ledger.ReceiveAsync(new ReceiveInventoryCommand(tenantId, warehouseId, binId, sku.SkuId, 5, 10m, "RON", "recv-aff-1"));

        var retried = await orders.RetryAllocationAsync(tenantId, unmapped.OrderId);
        Assert.Equal("RESERVED", retried?.Status);

        var shipment = await shipping.CreateShipmentAsync(new CreateShipmentCommand(
            tenantId, unmapped.OrderId, "fancourier", "default", "ship-aff-1"));
        Assert.NotNull(shipment.AllowedActions);
        Assert.Contains(shipment.AllowedActions, a => a.Action == "cancel_shipment");

        var reconciling = await workerStore.MarkReconcilingAsync(
            tenantId,
            shipment.ShipmentId,
            "Timeout calling carrier Bearer super_secret_token_value_12345");
        Assert.NotNull(reconciling);
        Assert.DoesNotContain("super_secret_token_value", reconciling.SafeErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(reconciling.AllowedActions);
        var waitAction = Assert.Single(reconciling.AllowedActions, a => a.Action == "wait_reconciliation");
        Assert.True(waitAction.Blocked);
    }

    private ServiceProvider BuildProviderWithOperationContext(IOperationContext opContext)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ControlPlaneConnectionString"] = fixture.ConnectionString,
                ["Database:Cells:shared-1"] = fixture.ConnectionString,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddDataProtection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero)));
        services.AddScoped<IOperationContext>(_ => opContext);
        services.AddPlatformData(config);
        services.AddControlPlaneModule();
        services.AddCatalogModule();
        services.AddIntegrationsModule();
        services.AddInventoryModule();
        services.AddOrdersModule();
        services.AddShippingModule();
        services.AddAutomationModule();
        services.AddInvoicingModule();
        return services.BuildServiceProvider();
    }

    private sealed class StubOperationContext(
        ActorIdentity actor,
        string correlationId,
        string? causationId = null) : IOperationContext
    {
        public ActorIdentity Actor { get; } = actor;
        public string CorrelationId { get; } = correlationId;
        public string? CausationId { get; } = causationId;
    }
}
