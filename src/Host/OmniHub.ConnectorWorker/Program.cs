using System.Diagnostics;
using OmniHub.Connectors.FanCourier;
using OmniHub.Connectors.Sandbox;
using OmniHub.Connectors.Sdk;
using OmniHub.Connectors.Shopify;
using OmniHub.Connectors.Vendure;
using OmniHub.ConnectorWorker;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Messaging;
using OmniHub.Platform.Observability;

var builder = WebApplication.CreateBuilder(args);

builder.AddOmniHubObservability(
    "OmniHub.ConnectorWorker",
    extraActivitySources: [ConnectorTelemetry.ActivitySourceName],
    extraMeters: [ConnectorTelemetry.MeterName]);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddTransient<WorkerCorrelationHandler>();
builder.Services.AddHttpClient<CoreApiClient>((sp, client) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var baseUrl = config["CoreApi:BaseUrl"] ?? "https://localhost:5001/";
    client.BaseAddress = new Uri(baseUrl, UriKind.Absolute);

    var workerKey = config["CoreApi:WorkerApiKey"];
    if (!string.IsNullOrWhiteSpace(workerKey))
    {
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-OmniHub-Worker-Key", workerKey);
    }
}).AddHttpMessageHandler<WorkerCorrelationHandler>();

builder.Services.AddSingleton<IChannelAccountConfigResolver>(sp => sp.GetRequiredService<CoreApiClient>());
builder.Services.AddSingleton<ITenantExecutionModeResolver>(sp => sp.GetRequiredService<CoreApiClient>());

builder.Services
    .AddPlatformMessaging()
    .AddSandboxConnector(builder.Configuration)
    .AddFanCourierConnector(builder.Configuration)
    .AddShopifyConnector(builder.Configuration)
    .AddVendureConnector(builder.Configuration);

builder.Services.AddSingleton<StockSyncCoalescer>();
builder.Services.AddHostedService<SyncJobWorker>();
builder.Services.AddHostedService<OutboxStockSyncWorker>();
builder.Services.AddHostedService<ShipmentDispatchWorker>();

var app = builder.Build();

// Secure by Design (Fail-Fast Startup): never run Production ConnectorWorker without a strong worker API key.
if (!app.Environment.IsDevelopment())
{
    ProductionSecretValidator.ValidateRequired(
        "OmniHub.ConnectorWorker",
        ("CoreApi:WorkerApiKey", app.Configuration["CoreApi:WorkerApiKey"]));
}

const int maxWebhookBodyBytes = 2 * 1024 * 1024;
var defaultWarehouseId = Guid.Parse("00000000-0000-0000-0000-000000000001");

app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", service = "OmniHub.ConnectorWorker" }));

// Isolated inbound webhook receiver (ADR-001 & ADR-003):
// Zero vendor header switches — each IOrderProvider declares its own signature & topic header names.
app.MapPost("/webhooks/{channelId}/{tenantId:guid}/{accountId}", async (
    string channelId,
    Guid tenantId,
    string accountId,
    HttpRequest httpRequest,
    IEnumerable<IOrderProvider> providers,
    IEnumerable<IInventoryWebhookProvider> inventoryProviders,
    CoreApiClient coreApi,
    CancellationToken ct) =>
{
    if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(accountId))
    {
        return Results.BadRequest(new { error = "Valid tenantId and accountId are required." });
    }

    var normalizedChannel = channelId.Trim().ToLowerInvariant();
    var provider = providers.FirstOrDefault(p =>
        string.Equals(p.ChannelId, normalizedChannel, StringComparison.OrdinalIgnoreCase));

    if (provider is null)
    {
        return Results.NotFound(new { error = $"Unknown webhook channel '{normalizedChannel}'." });
    }

    var signatureHeader = httpRequest.Headers[provider.WebhookSignatureHeaderName].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(signatureHeader))
    {
        return Results.Unauthorized();
    }

    if (httpRequest.ContentLength is > maxWebhookBodyBytes)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }

    using var buffer = new MemoryStream();
    var chunk = new byte[8192];
    int bytesRead;
    while ((bytesRead = await httpRequest.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
    {
        if (buffer.Length + bytesRead > maxWebhookBodyBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        buffer.Write(chunk, 0, bytesRead);
    }

    var webhookTopic = !string.IsNullOrWhiteSpace(provider.WebhookTopicHeaderName)
        ? httpRequest.Headers[provider.WebhookTopicHeaderName].FirstOrDefault()
        : null;

    var normalizedAccount = accountId.Trim();
    var rawBody = buffer.ToArray();
    var tid = new TenantId(tenantId);

    // Check if this webhook topic is an inbound inventory-level update (PullFromChannel mode).
    var invProvider = inventoryProviders.FirstOrDefault(p =>
        string.Equals(p.ChannelId, normalizedChannel, StringComparison.OrdinalIgnoreCase) &&
        p.CanHandleInventoryWebhook(webhookTopic));

    if (invProvider is not null)
    {
        CanonicalInventoryLevelEvent? stockEvent;
        try
        {
            stockEvent = await invProvider.ParseInventoryWebhookAsync(
                tid, normalizedAccount, rawBody, signatureHeader, webhookTopic, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }

        if (stockEvent is null)
        {
            return Results.Ok(new { ignored = true, topic = webhookTopic });
        }

        var idempotencyKey = $"ext-stock:{normalizedChannel}:{normalizedAccount}:{stockEvent.ExternalEventId ?? stockEvent.ExternalListingId}";
        var reconciled = await coreApi.ReconcileExternalStockAsync(
            tid,
            defaultWarehouseId,
            normalizedChannel,
            normalizedAccount,
            stockEvent.ExternalListingId,
            stockEvent.AvailableQty,
            idempotencyKey,
            ct).ConfigureAwait(false);

        return Results.Ok(new
        {
            topic = webhookTopic,
            reconciled.Found,
            reconciled.Changed,
            reconciled.OnHandDelta,
            reconciled.AllocatedOrdersCount,
        });
    }

    CanonicalOrderEvent canonical;
    try
    {
        canonical = await provider.ParseWebhookAsync(
            tid,
            normalizedAccount,
            rawBody,
            signatureHeader,
            webhookTopic,
            ct).ConfigureAwait(false);
    }
    catch (UnauthorizedAccessException)
    {
        return Results.Unauthorized();
    }

    var ingestResult = await coreApi.IngestOrderAsync(
        CanonicalOrderMapping.ToIngestCommand(canonical, normalizedAccount, defaultWarehouseId),
        ct).ConfigureAwait(false);

    return Results.Ok(new
    {
        orderId = ingestResult.OrderId,
        status = ingestResult.Status,
        alreadyIngested = ingestResult.AlreadyIngested,
    });
});

app.Run();

internal sealed class WorkerCorrelationHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!request.Headers.Contains(EdgeIdentitySigner.CorrelationIdHeader))
        {
            var correlationId = OperationContextExtensions.ResolveActiveTraceId() ?? Guid.CreateVersion7().ToString("N");
            request.Headers.TryAddWithoutValidation(EdgeIdentitySigner.CorrelationIdHeader, correlationId);
        }

        return base.SendAsync(request, cancellationToken);
    }
}

public partial class Program;
