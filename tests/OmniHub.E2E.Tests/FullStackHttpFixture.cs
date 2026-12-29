extern alias ApiHost;
extern alias EdgeProxyHost;
extern alias ConnectorWorkerHost;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OmniHub.Platform.Data;
using Testcontainers.PostgreSql;
using Xunit;
using Yarp.ReverseProxy.Forwarder;

namespace OmniHub.E2E.Tests;

[CollectionDefinition(Name)]
public sealed class FullStackHttpSuite : ICollectionFixture<FullStackHttpFixture>
{
    public const string Name = "FullStackHttp";
}

/// <summary>
/// Boots real OmniHub.Api, OmniHub.EdgeProxy (YARP BFF), and OmniHub.ConnectorWorker
/// in-memory against a real PostgreSQL instance (Testcontainers or OMNIHUB_TEST_PG_CS)
/// with Production fail-closed security settings enabled.
/// </summary>
public sealed class FullStackHttpFixture : IAsyncLifetime
{
    public const string EdgeSigningKey = "test-edge-signing-key-32-bytes-minimum-0123456789";
    public const string SessionSigningKey = "test-session-signing-key-32-bytes-minimum-9876543210";
    public const string AdminKey = "test-control-plane-admin-key-secret";
    public const string WorkerKey = "test-connector-worker-api-key-secret";

    private PostgreSqlContainer? _container;

    public string ConnectionString { get; private set; } = string.Empty;
    public WebApplicationFactory<ApiHost::Program> ApiFactory { get; private set; } = null!;
    public WebApplicationFactory<ConnectorWorkerHost::Program> WorkerFactory { get; private set; } = null!;
    public WebApplicationFactory<EdgeProxyHost::Program> EdgeProxyFactory { get; private set; } = null!;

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
                .WithDatabase("omnihub_e2e_test")
                .WithUsername("omnihub")
                .WithPassword("omnihub_test")
                .Build();

            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();
        }

        ApiFactory = new WebApplicationFactory<ApiHost::Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(Environments.Production);
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Database:ControlPlaneConnectionString"] = ConnectionString,
                        ["Database:Cells:shared-1"] = ConnectionString,
                        ["Security:EdgeSigningKey"] = EdgeSigningKey,
                        ["Security:ControlPlaneAdminKey"] = AdminKey,
                        ["Security:WorkerApiKey"] = WorkerKey,
                        ["Security:AllowUnsignedTenantHeader"] = "false",
                        ["ApiDocs:Enabled"] = "false",
                    });
                });
            });

        // Ensure API host initializes and run ControlPlane + DataPlane migrations.
        _ = ApiFactory.Server;
        using (var scope = ApiFactory.Services.CreateScope())
        {
            var migrator = scope.ServiceProvider.GetRequiredService<IDatabaseMigrator>();
            await migrator.MigrateConnectionAsync(ConnectionString, MigrationPlane.ControlPlane);
            await migrator.MigrateConnectionAsync(ConnectionString, MigrationPlane.DataPlane);
        }

        WorkerFactory = new WebApplicationFactory<ConnectorWorkerHost::Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(Environments.Production);
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["CoreApi:BaseUrl"] = "http://localhost/",
                        ["CoreApi:WorkerApiKey"] = WorkerKey,
                        ["Connectors:Shopify:AllowLocalEndpoints"] = "false",
                    });
                });
                builder.ConfigureTestServices(services =>
                {
                    // Remove polling background workers so HTTP webhook tests stay fast and deterministic.
                    services.RemoveAll<IHostedService>();
                    services.AddHttpClient("CoreApiClient")
                        .ConfigurePrimaryHttpMessageHandler(() => ApiFactory.Server.CreateHandler());
                });
            });

        _ = WorkerFactory.Server;

        EdgeProxyFactory = new WebApplicationFactory<EdgeProxyHost::Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(Environments.Production);
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ControlPlane:ApiBaseUrl"] = "http://localhost/",
                        ["Security:EdgeSigningKey"] = EdgeSigningKey,
                        ["Security:SessionSigningKey"] = SessionSigningKey,
                        ["Security:ControlPlaneAdminKey"] = AdminKey,
                        ["ReverseProxy:Clusters:shared-1-api:Destinations:primary:Address"] = "http://localhost/",
                        ["ReverseProxy:Clusters:connector-worker:Destinations:primary:Address"] = "http://localhost/",
                    });
                });
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient("ControlPlane")
                        .ConfigurePrimaryHttpMessageHandler(() => ApiFactory.Server.CreateHandler());
                    services.AddSingleton<IForwarderHttpClientFactory>(
                        new InMemoryForwarderHttpClientFactory(ApiFactory.Server, WorkerFactory.Server));
                });
            });

        _ = EdgeProxyFactory.Server;
    }

    public async Task DisposeAsync()
    {
        if (EdgeProxyFactory is not null)
        {
            await EdgeProxyFactory.DisposeAsync();
        }

        if (WorkerFactory is not null)
        {
            await WorkerFactory.DisposeAsync();
        }

        if (ApiFactory is not null)
        {
            await ApiFactory.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private sealed class InMemoryForwarderHttpClientFactory(TestServer apiServer, TestServer workerServer)
        : IForwarderHttpClientFactory
    {
        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context)
        {
            var target = string.Equals(context.ClusterId, "connector-worker", StringComparison.OrdinalIgnoreCase)
                ? workerServer
                : apiServer;
            return new HttpMessageInvoker(target.CreateHandler(), disposeHandler: true);
        }
    }
}
