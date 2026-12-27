using Microsoft.Extensions.DependencyInjection;
using OmniHub.Automation.Contracts;
using OmniHub.Invoicing.Contracts;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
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
}
