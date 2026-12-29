using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OmniHub.Automation.Contracts;
using OmniHub.ControlPlane.Contracts;
using OmniHub.Integrations.Contracts;
using OmniHub.Integrations.Module;
using OmniHub.Invoicing.Contracts;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;
using Xunit;

namespace OmniHub.Inventory.IntegrationTests;

[Collection(InventoryPostgresSuite.Name)]
public sealed class SecurityRegressionTests(InventoryPostgresFixture fixture)
{
    [Fact]
    public async Task Orders_Rejects_Invalid_Status_Allowlist_And_Unbounded_Payloads()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var orders = provider.GetRequiredService<IOrderIntake>();
        var tenantId = TenantId.New();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            orders.ListOrdersAsync(tenantId, "RESERVED; DROP TABLE orders; --"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            orders.BulkUpdateStatusAsync(tenantId, [Guid.CreateVersion7()], "HACKED_STATUS"));

        var tooManyLines = Enumerable.Range(0, 501)
            .Select(i => new IngestOrderLine($"SKU-{i}", 1, 1.00m, "USD"))
            .ToArray();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            orders.IngestAsync(new IngestOrderCommand(tenantId, "vendure", "EXT-1", Guid.CreateVersion7(), tooManyLines)));
    }

    [Fact]
    public async Task Automation_Rejects_Css_Injection_In_ColorHex()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var automation = provider.GetRequiredService<IAutomationEngine>();
        var tenantId = TenantId.New();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            automation.UpsertCustomStatusAsync(new UpsertCustomStatusCommand(
                tenantId, "VIP", "VIP", "red; background: url(https://evil.example)", 1)));
    }

    [Fact]
    public async Task Invoicing_Rejects_Invalid_Currency_And_Oversized_Series()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var invoicing = provider.GetRequiredService<IInvoicingService>();
        var tenantId = TenantId.New();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            invoicing.IssueInvoiceAsync(new IssueInvoiceCommand(
                tenantId, Guid.CreateVersion7(), "INV", 100m, 0.23m, "INVALID", "key-1")));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            invoicing.IssueInvoiceAsync(new IssueInvoiceCommand(
                tenantId, Guid.CreateVersion7(), "THIS-SERIES-IS-WAY-TOO-LONG", 100m, 0.23m, "USD", "key-2")));
    }

    [Fact]
    public async Task ControlPlane_Tenant_ExecutionMode_Defaults_FailClosed_To_Shadow_And_Supports_Live_Toggle()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var directory = provider.GetRequiredService<ITenantDirectory>();
        var resolver = provider.GetRequiredService<ITenantExecutionModeResolver>();

        // Unknown tenant must fail closed to Shadow
        Assert.Equal(TenantExecutionMode.Shadow, await resolver.GetExecutionModeAsync(TenantId.New()));

        var slug = $"pilot-{Guid.NewGuid():N}"[..16];
        var created = await directory.CreateTenantAsync(new CreateTenantCommand(slug, "Pilot Merchant"));
        Assert.Equal(TenantExecutionMode.Shadow, created.ExecutionMode);
        Assert.Equal(TenantExecutionMode.Shadow, await resolver.GetExecutionModeAsync(created.TenantId));

        // Graduate to Live
        var live = await directory.SetExecutionModeAsync(created.TenantId, TenantExecutionMode.Live);
        Assert.Equal(TenantExecutionMode.Live, live!.ExecutionMode);
        Assert.Equal(TenantExecutionMode.Live, await resolver.GetExecutionModeAsync(created.TenantId));

        // Instant kill switch back to Shadow
        var halted = await directory.SetExecutionModeAsync(created.TenantId, TenantExecutionMode.Shadow);
        Assert.Equal(TenantExecutionMode.Shadow, halted!.ExecutionMode);
        Assert.Equal(TenantExecutionMode.Shadow, await resolver.GetExecutionModeAsync(created.TenantId));
    }

    [Fact]
    public async Task Integrations_Recovers_From_Rotated_DataProtection_Key_On_Upsert()
    {
        var tenantId = TenantId.New();

        // 1. Encrypt credentials using ephemeral key ring A
        await using (var spA = BuildIntegrationsProviderWithEphemeralKey())
        {
            var storeA = spA.GetRequiredService<IChannelAccountStore>();
            await storeA.UpsertAccountAsync(new UpsertChannelAccountCommand(
                tenantId,
                "shopify",
                "zola-rot",
                "Zola",
                "https://zola.myshopify.com",
                new Dictionary<string, string>(),
                new Dictionary<string, string> { ["accessToken"] = "shpat_old_secret" }));
        }

        // 2. Simulate a rotated/missing DataProtection key ring (ephemeral key ring B)
        await using var spB = BuildIntegrationsProviderWithEphemeralKey();
        var storeB = spB.GetRequiredService<IChannelAccountStore>();

        // Reading unreadable secrets throws a clean operator-safe InvalidOperationException (not raw CryptographicException)
        var readEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storeB.GetResolvedAccountAsync(tenantId, "shopify", "zola-rot"));
        Assert.Contains("re-save credentials", readEx.Message, StringComparison.OrdinalIgnoreCase);

        // Re-saving fresh credentials overwrites the stale encrypted blob cleanly
        await storeB.UpsertAccountAsync(new UpsertChannelAccountCommand(
            tenantId,
            "shopify",
            "zola-rot",
            "Zola",
            "https://zola.myshopify.com",
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["accessToken"] = "shpat_new_secret" }));

        var resolved = await storeB.GetResolvedAccountAsync(tenantId, "shopify", "zola-rot");
        Assert.Equal("shpat_new_secret", resolved.AccessToken);
    }

    [Fact]
    public async Task ReconcileExternalStock_Preserves_Active_Reservations_And_Is_Idempotent()
    {
        var (provider, _, ledger, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var tenantId = TenantId.New();
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();
        var skuId = Guid.CreateVersion7();
        var orderId = Guid.CreateVersion7();

        await ledger.ReceiveAsync(new OmniHub.Inventory.Contracts.ReceiveInventoryCommand(
            tenantId, warehouseId, binId, skuId, 5, 10m, "RON", "recv-ext-1"));
        var res = await ledger.ReserveAsync(new OmniHub.Inventory.Contracts.ReserveInventoryCommand(
            tenantId, orderId, warehouseId, "res-ext-1", [new OmniHub.Inventory.Contracts.ReserveLineItem(skuId, 2)]));
        Assert.True(res.Succeeded);

        // External store reports 10 available -> desired on_hand = 10 + 2 reserved = 12 (delta +7)
        var up = await ledger.ReconcileExternalStockAsync(new OmniHub.Inventory.Contracts.ReconcileExternalStockCommand(
            tenantId, warehouseId, skuId, ExternalAvailableQty: 10, "shopify", "zola", "ext-stock-1"));
        Assert.True(up.Changed);
        Assert.Equal(7, up.OnHandDelta);
        Assert.Equal(12, up.NewOnHandQty);
        Assert.Equal(10, up.NewAvailableQty);

        // Idempotent replay with same key is a clean no-op
        var replay = await ledger.ReconcileExternalStockAsync(new OmniHub.Inventory.Contracts.ReconcileExternalStockCommand(
            tenantId, warehouseId, skuId, ExternalAvailableQty: 10, "shopify", "zola", "ext-stock-1"));
        Assert.False(replay.Changed);
        Assert.Equal(0, replay.OnHandDelta);

        // External store drops to 0 available -> preserves 2 reserved (on_hand = 2, available = 0)
        var down = await ledger.ReconcileExternalStockAsync(new OmniHub.Inventory.Contracts.ReconcileExternalStockCommand(
            tenantId, warehouseId, skuId, ExternalAvailableQty: 0, "shopify", "zola", "ext-stock-2"));
        Assert.True(down.Changed);
        Assert.Equal(-10, down.OnHandDelta);
        Assert.Equal(2, down.NewOnHandQty);
        Assert.Equal(0, down.NewAvailableQty);
    }

    private ServiceProvider BuildIntegrationsProviderWithEphemeralKey()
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
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddPlatformData(config);
        services.AddIntegrationsModule();
        return services.BuildServiceProvider();
    }
}
