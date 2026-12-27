using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using OmniHub.Automation.Module;
using OmniHub.Catalog.Module;
using OmniHub.ControlPlane.Module;
using OmniHub.Inventory.Module;
using OmniHub.Invoicing.Module;
using OmniHub.Orders.Module;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;
using OmniHub.Platform.Messaging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITenantContext, HttpTenantContext>();
builder.Services.AddSingleton(new ActivitySource("OmniHub.Api"));
builder.Services.AddSignalR();
builder.Services.AddOpenApi();

var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
if (!string.IsNullOrWhiteSpace(otlpEndpoint))
{
    builder.Logging.AddOpenTelemetry(logging =>
    {
        logging.IncludeFormattedMessage = true;
        logging.IncludeScopes = true;
        logging.AddOtlpExporter();
    });

    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService("OmniHub.Api"))
        .WithTracing(tracing => tracing
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddSource("OmniHub.Api")
            .AddSource("Npgsql")
            .AddOtlpExporter())
        .WithMetrics(metrics => metrics
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddMeter("Npgsql")
            .AddOtlpExporter());
}

builder.Services
    .AddPlatformData(builder.Configuration)
    .AddPlatformMessaging()
    .AddControlPlaneModule()
    .AddCatalogModule()
    .AddInventoryModule()
    .AddOrdersModule()
    .AddAutomationModule()
    .AddInvoicingModule();

var app = builder.Build();

if (app.Configuration.GetValue("Database:AutoMigrate", false))
{
    var migrator = app.Services.GetRequiredService<IDatabaseMigrator>();
    await migrator.MigrateControlPlaneAsync();
    await migrator.MigrateCellAsync("shared-1");
}

app.MapOpenApi();
app.MapScalarApiReference(options =>
{
    options.Title = "OmniHub API";
    options.Theme = ScalarTheme.DeepSpace;
});

app.MapGet("/", () => Results.Redirect("/scalar/v1")).ExcludeFromDescription();
app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", service = "OmniHub.Api" })).WithTags("System");

app.MapControlPlaneEndpoints();
app.MapCatalogEndpoints();
app.MapInventoryEndpoints();
app.MapOrdersEndpoints();
app.MapAutomationEndpoints();
app.MapInvoicingEndpoints();
app.MapHub<OperationsHub>("/hubs/operations");

app.Run();

internal sealed class HttpTenantContext(IHttpContextAccessor accessor) : ITenantContext
{
    public TenantId TenantId
    {
        get
        {
            var raw = accessor.HttpContext?.Request.Headers["X-Tenant-Id"].FirstOrDefault();
            return Guid.TryParse(raw, out var id) ? new TenantId(id) : TenantId.Empty;
        }
    }

    public string? TenantSlug => accessor.HttpContext?.Request.Headers["X-Tenant-Slug"].FirstOrDefault();
}

internal sealed class OperationsHub : Hub
{
    public Task JoinTenantGroup(string tenantId) => Groups.AddToGroupAsync(Context.ConnectionId, $"tenant:{tenantId}");
}

public partial class Program;
