using System.Reflection;
using NetArchTest.Rules;
using OmniHub.Automation.Contracts;
using OmniHub.Automation.Module;
using OmniHub.Catalog.Contracts;
using OmniHub.Catalog.Module;
using OmniHub.Connectors.FanCourier;
using OmniHub.Connectors.Sandbox;
using OmniHub.Connectors.Shopify;
using OmniHub.Connectors.Vendure;
using OmniHub.ControlPlane.Contracts;
using OmniHub.ControlPlane.Module;
using OmniHub.Integrations.Contracts;
using OmniHub.Integrations.Module;
using OmniHub.Inventory.Contracts;
using OmniHub.Inventory.Module;
using OmniHub.Invoicing.Contracts;
using OmniHub.Invoicing.Module;
using OmniHub.Orders.Contracts;
using OmniHub.Orders.Module;
using OmniHub.Shipping.Contracts;
using OmniHub.Shipping.Module;
using Xunit;

namespace OmniHub.ArchTests;

public sealed class ModularMonolithBoundaryTests
{
    private static readonly Assembly ControlPlaneContractsAssembly = typeof(ITenantDirectory).Assembly;
    private static readonly Assembly ControlPlaneModuleAssembly = typeof(ControlPlaneModule).Assembly;

    private static readonly Assembly[] DataPlaneContracts =
    [
        typeof(IAutomationEngine).Assembly,
        typeof(ICatalogService).Assembly,
        typeof(IChannelAccountStore).Assembly,
        typeof(IInventoryLedger).Assembly,
        typeof(IInvoicingService).Assembly,
        typeof(IOrderIntake).Assembly,
        typeof(IShippingService).Assembly,
    ];

    private static readonly Assembly[] DataPlaneModules =
    [
        typeof(AutomationModule).Assembly,
        typeof(CatalogModule).Assembly,
        typeof(IntegrationsModule).Assembly,
        typeof(InventoryModule).Assembly,
        typeof(InvoicingModule).Assembly,
        typeof(OrdersModule).Assembly,
        typeof(ShippingModule).Assembly,
    ];

    private static readonly Assembly[] ConnectorAssemblies =
    [
        typeof(FanCourierConnectorRegistration).Assembly,
        typeof(SandboxConnectorRegistration).Assembly,
        typeof(ShopifyConnectorRegistration).Assembly,
        typeof(VendureConnectorRegistration).Assembly,
    ];

    private static Assembly[] AllContracts => [ControlPlaneContractsAssembly, .. DataPlaneContracts];
    private static Assembly[] AllModules => [ControlPlaneModuleAssembly, .. DataPlaneModules];

    [Fact]
    public void Rule1_Contracts_Must_Remain_Pure_Without_Infrastructure_Or_Module_Dependencies()
    {
        string[] forbidden =
        [
            "OmniHub.Platform.Data",
            "OmniHub.Platform.Messaging",
            "Npgsql",
            "Dapper",
            "Microsoft.AspNetCore",
            "OmniHub.Connectors",
        ];

        foreach (var assembly in AllContracts)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOnAny(forbidden)
                .GetResult();

            Assert.True(result.IsSuccessful, $"Contract assembly {assembly.GetName().Name} has forbidden dependencies: {FormatFailures(result)}");

            var referencedModules = assembly.GetReferencedAssemblies()
                .Where(a => a.Name is not null && a.Name.EndsWith(".Module", StringComparison.Ordinal))
                .Select(a => a.Name!)
                .ToArray();

            Assert.Empty(referencedModules);
        }
    }

    [Fact]
    public void Rule2_Modules_Must_Not_Reference_Sibling_Modules_Or_Connectors()
    {
        foreach (var module in AllModules)
        {
            var ownName = module.GetName().Name!;
            var forbiddenSiblingModules = AllModules
                .Select(m => m.GetName().Name!)
                .Where(name => !string.Equals(name, ownName, StringComparison.Ordinal))
                .Append("OmniHub.Connectors")
                .ToArray();

            var result = Types.InAssembly(module)
                .ShouldNot()
                .HaveDependencyOnAny(forbiddenSiblingModules)
                .GetResult();

            Assert.True(result.IsSuccessful, $"Module {ownName} must not depend on sibling modules or connectors: {FormatFailures(result)}");

            var illegalRefs = module.GetReferencedAssemblies()
                .Select(a => a.Name)
                .Where(name => name is not null && forbiddenSiblingModules.Any(f => name.StartsWith(f, StringComparison.Ordinal)))
                .ToArray();

            Assert.Empty(illegalRefs);
        }
    }

    [Fact]
    public void Rule3_Modules_Must_Not_Reference_Npgsql_Directly()
    {
        foreach (var module in AllModules)
        {
            var result = Types.InAssembly(module)
                .ShouldNot()
                .HaveDependencyOn("Npgsql")
                .GetResult();

            Assert.True(result.IsSuccessful, $"Module {module.GetName().Name} must acquire connections via ITenantDbRouter, not Npgsql directly: {FormatFailures(result)}");

            var npgsqlRefs = module.GetReferencedAssemblies()
                .Where(a => string.Equals(a.Name, "Npgsql", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            Assert.Empty(npgsqlRefs);
        }
    }

    [Fact]
    public void Rule4_ControlPlane_Must_Remain_Isolated_From_DataPlane()
    {
        var dataPlaneNamespaces = DataPlaneContracts
            .Concat(DataPlaneModules)
            .Select(a => a.GetName().Name!)
            .ToArray();

        var controlPlaneResult = Types.InAssembly(ControlPlaneModuleAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(dataPlaneNamespaces)
            .GetResult();

        Assert.True(controlPlaneResult.IsSuccessful, $"ControlPlane must not depend on DataPlane: {FormatFailures(controlPlaneResult)}");

        var illegalControlPlaneRefs = ControlPlaneModuleAssembly.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(name => name is not null && dataPlaneNamespaces.Contains(name, StringComparer.Ordinal))
            .ToArray();

        Assert.Empty(illegalControlPlaneRefs);
    }

    [Fact]
    public void Rule5_Modules_May_Expose_Only_Their_Single_Static_Module_Registration_Class()
    {
        foreach (var module in AllModules)
        {
            var publicTypes = module.GetExportedTypes();

            Assert.Single(publicTypes);
            var registrationType = publicTypes[0];
            Assert.EndsWith("Module", registrationType.Name, StringComparison.Ordinal);
            Assert.True(
                registrationType is { IsAbstract: true, IsSealed: true },
                $"Public entrypoint {registrationType.FullName} must be a static class.");
        }
    }

    [Fact]
    public void Rule6_Connectors_Must_Be_Isolated_And_Expose_Only_Registration_Class()
    {
        string[] forbidden =
        [
            "OmniHub.Platform.Data",
            "Npgsql",
            "Dapper",
        ];

        foreach (var connector in ConnectorAssemblies)
        {
            var ownName = connector.GetName().Name!;
            var forbiddenSiblings = ConnectorAssemblies
                .Select(c => c.GetName().Name!)
                .Where(name => !string.Equals(name, ownName, StringComparison.Ordinal))
                .Concat(AllModules.Select(m => m.GetName().Name!))
                .Concat(forbidden)
                .ToArray();

            var result = Types.InAssembly(connector)
                .ShouldNot()
                .HaveDependencyOnAny(forbiddenSiblings)
                .GetResult();

            Assert.True(result.IsSuccessful, $"Connector {ownName} violates isolation: {FormatFailures(result)}");

            var publicTypes = connector.GetExportedTypes();
            Assert.Single(publicTypes);
            Assert.EndsWith("ConnectorRegistration", publicTypes[0].Name, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Rule7_Api_Host_Must_Not_Reference_Vendor_Connectors_Or_Dapper_Directly()
    {
        var apiAssembly = Assembly.Load("OmniHub.Api");
        string[] forbidden =
        [
            "OmniHub.Connectors",
            "Dapper",
            "Npgsql",
        ];

        var result = Types.InAssembly(apiAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(forbidden)
            .GetResult();

        Assert.True(result.IsSuccessful, $"OmniHub.Api must not depend on connectors, Dapper, or Npgsql directly: {FormatFailures(result)}");

        var illegalRefs = apiAssembly.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(name => name is not null && forbidden.Any(f => name.StartsWith(f, StringComparison.Ordinal)))
            .ToArray();

        Assert.Empty(illegalRefs);
    }

    [Fact]
    public void Rule8_ConnectorWorker_Must_Not_Reference_PlatformData_Or_DomainModules()
    {
        var workerAssembly = typeof(OmniHub.ConnectorWorker.StockSyncCoalescer).Assembly;
        var forbidden = AllModules
            .Select(m => m.GetName().Name!)
            .Concat(["OmniHub.Platform.Data", "Npgsql", "Dapper"])
            .ToArray();

        var result = Types.InAssembly(workerAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(forbidden)
            .GetResult();

        Assert.True(result.IsSuccessful, $"OmniHub.ConnectorWorker must stay DB-free and module-free (ADR-001): {FormatFailures(result)}");

        var illegalRefs = workerAssembly.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(name => name is not null && forbidden.Any(f => name.StartsWith(f, StringComparison.Ordinal)))
            .ToArray();

        Assert.Empty(illegalRefs);
    }

    private static string FormatFailures(TestResult result) =>
        result.FailingTypeNames is null ? "none" : string.Join(", ", result.FailingTypeNames);
}
