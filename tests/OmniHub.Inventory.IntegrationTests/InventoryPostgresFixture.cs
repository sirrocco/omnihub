using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OmniHub.Automation.Module;
using OmniHub.Catalog.Module;
using OmniHub.ControlPlane.Module;
using OmniHub.Integrations.Module;
using OmniHub.Inventory.Contracts;
using OmniHub.Inventory.Module;
using OmniHub.Invoicing.Module;
using OmniHub.Orders.Module;
using OmniHub.Platform.Data;
using OmniHub.Shipping.Module;
using Testcontainers.PostgreSql;
using Xunit;

namespace OmniHub.Inventory.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class InventoryPostgresSuite : ICollectionFixture<InventoryPostgresFixture>
{
    public const string Name = "InventoryPostgres";
}

public sealed class InventoryPostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private ServiceProvider? _rootProvider;

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var externalCs = Environment.GetEnvironmentVariable("OMNIHUB_TEST_PG_CS");
        if (!string.IsNullOrWhiteSpace(externalCs))
        {
            ConnectionString = externalCs;
        }
        else
        {
            _container = new PostgreSqlBuilder("postgres:16-alpine")
                .WithDatabase("omnihub_test")
                .WithUsername("omnihub")
                .WithPassword("omnihub_test")
                .Build();

            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();
        }

        _rootProvider = BuildServiceProvider(TimeProvider.System);
        var migrator = _rootProvider.GetRequiredService<IDatabaseMigrator>();
        await migrator.MigrateConnectionAsync(ConnectionString, MigrationPlane.ControlPlane);
        await migrator.MigrateConnectionAsync(ConnectionString, MigrationPlane.DataPlane);
    }

    public ServiceProvider BuildServiceProvider(TimeProvider timeProvider)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ControlPlaneConnectionString"] = ConnectionString,
                ["Database:Cells:shared-1"] = ConnectionString,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddDataProtection();
        services.AddSingleton(timeProvider);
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

    public (ServiceProvider Provider, FakeTimeProvider Clock, IInventoryLedger Ledger, ITenantDbRouter DbRouter) CreateScopeWithFakeClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var provider = BuildServiceProvider(clock);
        var ledger = provider.GetRequiredService<IInventoryLedger>();
        var dbRouter = provider.GetRequiredService<ITenantDbRouter>();
        return (provider, clock, ledger, dbRouter);
    }

    public async Task DisposeAsync()
    {
        if (_rootProvider is not null)
        {
            await _rootProvider.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
