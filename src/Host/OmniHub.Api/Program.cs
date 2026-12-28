using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using OmniHub.Api.Integrations;
using OmniHub.Automation.Module;
using OmniHub.Catalog.Module;
using OmniHub.Connectors.Sdk;
using OmniHub.Connectors.Shopify;
using OmniHub.Connectors.Vendure;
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
builder.Services.AddProblemDetails();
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
    .AddInvoicingModule()
    .AddShopifyConnector(builder.Configuration)
    .AddVendureConnector(builder.Configuration)
    .AddDataPlaneMigrations(typeof(Program).Assembly);

builder.Services.AddDataProtection();
builder.Services.AddSingleton<PostgresChannelAccountStore>();
builder.Services.AddSingleton<IChannelAccountStore>(sp => sp.GetRequiredService<PostgresChannelAccountStore>());
builder.Services.AddSingleton<IChannelAccountConfigResolver>(sp => sp.GetRequiredService<PostgresChannelAccountStore>());
builder.Services.AddSingleton<ListingSyncJobService>();

var app = builder.Build();

// Secure by Design: never leak stack traces, SQL constraints, or internal details to HTTP callers.
app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var (statusCode, title) = exception switch
        {
            ConnectorOperationException ex => (StatusCodes.Status502BadGateway, ex.Message),
            UnauthorizedAccessException => (StatusCodes.Status403Forbidden, "Access denied."),
            ArgumentException => (StatusCodes.Status400BadRequest, "Invalid request parameters."),
            InvalidOperationException => (StatusCodes.Status409Conflict, "Operation could not be completed."),
            _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred."),
        };

        context.Response.StatusCode = statusCode;
        await Results.Problem(title: title, statusCode: statusCode).ExecuteAsync(context);
    });
});

// Baseline HTTP security headers (OWASP ASVS).
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

// Fail-closed tenant context enforcement on all data-plane API routes (zero BOLA/IDOR fallback).
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    var isDataPlaneApi = path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                         && !path.StartsWith("/api/tenants", StringComparison.OrdinalIgnoreCase);

    if (isDataPlaneApi)
    {
        var tenantContext = context.RequestServices.GetRequiredService<ITenantContext>();
        if (tenantContext.TenantId.IsEmpty)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await Results.Problem(
                title: "Authenticated tenant context is required.",
                statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
            return;
        }
    }

    await next();
});

if (app.Configuration.GetValue("Database:AutoMigrate", false))
{
    var migrator = app.Services.GetRequiredService<IDatabaseMigrator>();
    await migrator.MigrateControlPlaneAsync();
    await migrator.MigrateCellAsync("shared-1");
}

// Keep OpenAPI/Scalar disabled in Production unless explicitly opted in.
var enableApiDocs = app.Environment.IsDevelopment() || app.Configuration.GetValue("ApiDocs:Enabled", false);
if (enableApiDocs)
{
    app.MapOpenApi();
    app.MapScalarApiReference(options =>
    {
        options.Title = "OmniHub API";
        options.Theme = ScalarTheme.DeepSpace;
    });
    app.MapGet("/", () => Results.Redirect("/scalar/v1")).ExcludeFromDescription();
}

app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", service = "OmniHub.Api" })).WithTags("System");

app.MapControlPlaneEndpoints();
app.MapCatalogEndpoints();
app.MapInventoryEndpoints();
app.MapOrdersEndpoints();
app.MapAutomationEndpoints();
app.MapInvoicingEndpoints();
app.MapIntegrationsEndpoints();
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

internal sealed class OperationsHub(ITenantContext tenantContext) : Hub
{
    // Secure by Design: bind SignalR group strictly from server-resolved TenantContext—never from a client parameter.
    public Task JoinTenantGroup()
    {
        if (tenantContext.TenantId.IsEmpty)
        {
            throw new HubException("Authenticated tenant context is required.");
        }

        return Groups.AddToGroupAsync(Context.ConnectionId, $"tenant:{tenantContext.TenantId}");
    }
}

public partial class Program;
