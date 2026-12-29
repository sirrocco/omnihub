using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using OmniHub.Api;
using OmniHub.Automation.Module;
using OmniHub.Catalog.Module;
using OmniHub.ControlPlane.Module;
using OmniHub.Integrations.Module;
using OmniHub.Inventory.Module;
using OmniHub.Invoicing.Module;
using OmniHub.Orders.Module;
using OmniHub.Shipping.Module;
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
    .AddIntegrationsModule()
    .AddInventoryModule()
    .AddOrdersModule()
    .AddShippingModule()
    .AddAutomationModule()
    .AddInvoicingModule();

var app = builder.Build();

// Secure by Design: never leak stack traces, SQL constraints, or internal details to HTTP callers.
app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var (statusCode, title) = exception switch
        {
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

// Fail-closed security boundary enforcement:
// 1. /internal/worker/* requires a valid X-OmniHub-Worker-Key (constant-time comparison).
// 2. /api/tenants/* requires X-OmniHub-Admin-Key (except dev-mode slug lookup when explicitly enabled).
// 3. All other /api/* routes require a verified TenantId (signed by EdgeProxy or dev-mode opt-in).
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    var config = context.RequestServices.GetRequiredService<IConfiguration>();
    var env = context.RequestServices.GetRequiredService<IHostEnvironment>();

    if (path.StartsWith("/internal/worker", StringComparison.OrdinalIgnoreCase))
    {
        var expectedWorkerKey = config["Security:WorkerApiKey"];
        var providedWorkerKey = context.Request.Headers["X-OmniHub-Worker-Key"].FirstOrDefault();
        if (!FixedTimeSecretEquals(expectedWorkerKey, providedWorkerKey))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await Results.Problem(title: "Worker authentication required.", statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
            return;
        }

        await next();
        return;
    }

    if (path.StartsWith("/api/tenants", StringComparison.OrdinalIgnoreCase))
    {
        var allowDevOpenSlugLookup = env.IsDevelopment()
                                     && config.GetValue("Security:AllowUnsignedTenantHeader", false)
                                     && HttpMethods.IsGet(context.Request.Method)
                                     && path.StartsWith("/api/tenants/by-slug/", StringComparison.OrdinalIgnoreCase);

        if (!allowDevOpenSlugLookup)
        {
            var expectedAdminKey = config["Security:ControlPlaneAdminKey"];
            var providedAdminKey = context.Request.Headers["X-OmniHub-Admin-Key"].FirstOrDefault();
            if (!FixedTimeSecretEquals(expectedAdminKey, providedAdminKey))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await Results.Problem(title: "Control plane authorization required.", statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
                return;
            }
        }

        await next();
        return;
    }

    if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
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
app.MapIntegrationsEndpoints();
app.MapInventoryEndpoints();
app.MapOrdersEndpoints();
app.MapShippingEndpoints();
app.MapAutomationEndpoints();
app.MapInvoicingEndpoints();
app.MapInternalWorkerEndpoints();
app.MapHub<OperationsHub>("/hubs/operations");

app.Run();

static bool FixedTimeSecretEquals(string? expected, string? provided)
{
    if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(provided))
    {
        return false;
    }

    var expectedBytes = Encoding.UTF8.GetBytes(expected);
    var providedBytes = Encoding.UTF8.GetBytes(provided);
    return expectedBytes.Length == providedBytes.Length &&
           CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
}

internal sealed class HttpTenantContext(
    IHttpContextAccessor accessor,
    IConfiguration configuration,
    IHostEnvironment environment,
    TimeProvider timeProvider) : ITenantContext
{
    private static readonly TimeSpan MaxEdgeSignatureSkew = TimeSpan.FromMinutes(5);

    public TenantId TenantId
    {
        get
        {
            var httpContext = accessor.HttpContext;
            if (httpContext is null)
            {
                return TenantId.Empty;
            }

            var rawTenantId = httpContext.Request.Headers["X-Tenant-Id"].FirstOrDefault();
            if (!Guid.TryParse(rawTenantId, out var parsedId) || parsedId == Guid.Empty)
            {
                return TenantId.Empty;
            }

            var slug = httpContext.Request.Headers["X-Tenant-Slug"].FirstOrDefault() ?? string.Empty;
            var edgeSigningKey = configuration["Security:EdgeSigningKey"];
            var providedSig = httpContext.Request.Headers["X-OmniHub-Edge-Sig"].FirstOrDefault();
            var providedTs = httpContext.Request.Headers["X-OmniHub-Edge-Timestamp"].FirstOrDefault();

            // Production path: verify HMAC-SHA256 signature stamped by OmniHub.EdgeProxy (zero BOLA/IDOR spoofing).
            if (!string.IsNullOrWhiteSpace(edgeSigningKey) &&
                !string.IsNullOrWhiteSpace(providedSig) &&
                long.TryParse(providedTs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds))
            {
                var signedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                if (Math.Abs((timeProvider.GetUtcNow() - signedAt).TotalSeconds) <= MaxEdgeSignatureSkew.TotalSeconds)
                {
                    var payload = $"{parsedId:D}:{slug}:{unixSeconds}";
                    var expectedSig = Convert.ToHexStringLower(
                        HMACSHA256.HashData(Encoding.UTF8.GetBytes(edgeSigningKey), Encoding.UTF8.GetBytes(payload)));

                    var expectedBytes = Encoding.UTF8.GetBytes(expectedSig);
                    var providedBytes = Encoding.UTF8.GetBytes(providedSig.Trim().ToLowerInvariant());
                    if (expectedBytes.Length == providedBytes.Length &&
                        CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
                    {
                        return new TenantId(parsedId);
                    }
                }

                return TenantId.Empty;
            }

            // Local development opt-in only (never enabled in Production).
            if (environment.IsDevelopment() && configuration.GetValue("Security:AllowUnsignedTenantHeader", false))
            {
                return new TenantId(parsedId);
            }

            return TenantId.Empty;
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
