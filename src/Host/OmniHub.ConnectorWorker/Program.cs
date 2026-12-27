using OmniHub.Connectors.Sandbox;
using OmniHub.Connectors.Shopify;
using OmniHub.Connectors.Vendure;
using OmniHub.ConnectorWorker;
using OmniHub.Platform.Messaging;

var builder = Host.CreateApplicationBuilder(args);

builder.Services
    .AddPlatformMessaging()
    .AddSandboxConnector(builder.Configuration)
    .AddShopifyConnector(builder.Configuration)
    .AddVendureConnector(builder.Configuration);

builder.Services.AddSingleton<StockSyncCoalescer>();

var host = builder.Build();
await host.RunAsync();
