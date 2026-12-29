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
using OmniHub.Platform.Observability;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<HttpIdentityContext>();
builder.Services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<HttpIdentityContext>());
builder.Services.AddScoped<IUserContext>(sp => sp.GetRequiredService<HttpIdentityContext>());
builder.Services.AddSingleton(new ActivitySource("OmniHub.Api"));
builder.Services.AddProblemDetails();
builder.Services.AddSignalR();
builder.Services.AddOpenApi();

builder.AddOmniHubObservability(
    "OmniHub.Api",
    extraActivitySources: ["OmniHub.Api", "Npgsql"],
    extraMeters: ["Npgsql"]);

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

// Fail-closed security & RBAC boundary enforcement:
// 1. /internal/worker/* requires a valid X-OmniHub-Worker-Key (constant-time comparison).
// 2. /internal/auth/* requires X-OmniHub-Admin-Key ONLY (never browser sessions).
// 3. /api/tenants/* requires X-OmniHub-Admin-Key OR an authenticated Platform Admin session.
// 4. All other /api/* and /hubs/* routes require a verified TenantId + UserContext (HMAC-signed by EdgeProxy)
//    and enforce must-change-password + fail-closed endpoint-metadata permissions.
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

    if (path.StartsWith("/internal/auth", StringComparison.OrdinalIgnoreCase))
    {
        var expectedAdminKey = config["Security:ControlPlaneAdminKey"];
        var providedAdminKey = context.Request.Headers["X-OmniHub-Admin-Key"].FirstOrDefault();
        if (!FixedTimeSecretEquals(expectedAdminKey, providedAdminKey))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await Results.Problem(title: "Internal BFF authentication required.", statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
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
            var isValidAdminKey = FixedTimeSecretEquals(expectedAdminKey, providedAdminKey);

            var userContext = context.RequestServices.GetRequiredService<IUserContext>();
            var isPlatformAdminSession = userContext.IsAuthenticated && userContext.IsPlatformAdmin && !userContext.MustChangePassword;

            if (!isValidAdminKey && !isPlatformAdminSession)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await Results.Problem(title: "Control plane authorization required.", statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
                return;
            }
        }

        await next();
        return;
    }

    var isApiRoute = path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);
    var isHubRoute = path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase);
    if (isApiRoute || isHubRoute)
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

        var userContext = context.RequestServices.GetRequiredService<IUserContext>();
        if (userContext.MustChangePassword)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await Results.Problem(
                title: "Password change required before accessing workspace.",
                statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
            return;
        }

        if (isApiRoute)
        {
            // Fail-closed endpoint metadata RBAC: every /api/* endpoint must explicitly declare
            // RequiredPermissionMetadata (either a specific permission or AnyTenantMember).
            var endpoint = context.GetEndpoint();
            if (endpoint is not null)
            {
                var permMeta = endpoint.Metadata.GetMetadata<RequiredPermissionMetadata>();
                if (permMeta is null ||
                    (permMeta.Permission is not null && !userContext.HasPermission(permMeta.Permission)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await Results.Problem(
                        title: "Insufficient permissions for this operation.",
                        statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
                    return;
                }
            }
        }
    }

    await next();
});

if (app.Environment.IsDevelopment() && app.Configuration.GetValue("Database:AutoMigrate", false))
{
    var migrator = app.Services.GetRequiredService<IDatabaseMigrator>();
    await migrator.MigrateControlPlaneAsync();
    await migrator.MigrateCellAsync("shared-1");
}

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

internal sealed class HttpIdentityContext(
    IHttpContextAccessor accessor,
    IConfiguration configuration,
    IHostEnvironment environment,
    TimeProvider timeProvider) : ITenantContext, IUserContext
{
    private static readonly TimeSpan MaxEdgeSignatureSkew = TimeSpan.FromMinutes(5);
    private static readonly HashSet<string> EmptyPermissions = new(StringComparer.Ordinal);
    private static readonly HashSet<string> AllPermissions = new(TenantPermissions.All, StringComparer.Ordinal);

    private bool _resolved;
    private TenantId _tenantId = TenantId.Empty;
    private string? _tenantSlug;
    private Guid _userId;
    private bool _isAuthenticated;
    private bool _isPlatformAdmin;
    private bool _mustChangePassword;
    private IReadOnlySet<string> _permissions = EmptyPermissions;

    public TenantId TenantId { get { EnsureResolved(); return _tenantId; } }
    public string? TenantSlug { get { EnsureResolved(); return _tenantSlug; } }
    public Guid UserId { get { EnsureResolved(); return _userId; } }
    public bool IsAuthenticated { get { EnsureResolved(); return _isAuthenticated; } }
    public bool IsPlatformAdmin { get { EnsureResolved(); return _isPlatformAdmin; } }
    public bool MustChangePassword { get { EnsureResolved(); return _mustChangePassword; } }
    public IReadOnlySet<string> Permissions { get { EnsureResolved(); return _permissions; } }

    private void EnsureResolved()
    {
        if (_resolved) return;
        _resolved = true;

        var httpContext = accessor.HttpContext;
        if (httpContext is null) return;

        var rawTenantId = httpContext.Request.Headers[EdgeIdentitySigner.TenantIdHeader].FirstOrDefault();
        if (!Guid.TryParse(rawTenantId, out var parsedTenantId) || parsedTenantId == Guid.Empty)
        {
            return;
        }

        var slug = httpContext.Request.Headers[EdgeIdentitySigner.TenantSlugHeader].FirstOrDefault() ?? string.Empty;
        var edgeSigningKey = configuration["Security:EdgeSigningKey"];
        var providedSig = httpContext.Request.Headers[EdgeIdentitySigner.SignatureHeader].FirstOrDefault();
        var providedTs = httpContext.Request.Headers[EdgeIdentitySigner.TimestampHeader].FirstOrDefault();

        // Production path: verify full-claim HMAC-SHA256 signature stamped by OmniHub.EdgeProxy.
        if (!string.IsNullOrWhiteSpace(edgeSigningKey) &&
            !string.IsNullOrWhiteSpace(providedSig) &&
            EdgeIdentitySigner.TryParseTimestamp(providedTs, out var unixSeconds))
        {
            var rawUserId = httpContext.Request.Headers[EdgeIdentitySigner.UserIdHeader].FirstOrDefault();
            if (!Guid.TryParse(rawUserId, out var parsedUserId) || parsedUserId == Guid.Empty)
            {
                return;
            }

            var permsCsv = httpContext.Request.Headers[EdgeIdentitySigner.UserPermissionsHeader].FirstOrDefault() ?? string.Empty;
            var isPlatformAdmin = string.Equals(httpContext.Request.Headers[EdgeIdentitySigner.PlatformAdminHeader].FirstOrDefault(), "1", StringComparison.Ordinal);
            var mustChangePassword = string.Equals(httpContext.Request.Headers[EdgeIdentitySigner.MustChangePasswordHeader].FirstOrDefault(), "1", StringComparison.Ordinal);

            if (!EdgeIdentitySigner.VerifySignature(
                    edgeSigningKey,
                    parsedTenantId,
                    slug,
                    parsedUserId,
                    isPlatformAdmin,
                    mustChangePassword,
                    permsCsv,
                    unixSeconds,
                    providedSig,
                    timeProvider.GetUtcNow(),
                    MaxEdgeSignatureSkew))
            {
                return;
            }

            _tenantId = new TenantId(parsedTenantId);
            _tenantSlug = slug;
            _userId = parsedUserId;
            _isAuthenticated = true;
            _isPlatformAdmin = isPlatformAdmin;
            _mustChangePassword = mustChangePassword;
            _permissions = string.IsNullOrWhiteSpace(permsCsv)
                ? EmptyPermissions
                : new HashSet<string>(permsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
            return;
        }

        // Local development opt-in only (never enabled in Production).
        if (environment.IsDevelopment() && configuration.GetValue("Security:AllowUnsignedTenantHeader", false))
        {
            _tenantId = new TenantId(parsedTenantId);
            _tenantSlug = slug;
            _isAuthenticated = true;
            _permissions = AllPermissions;
        }
    }
}

internal sealed class OperationsHub(ITenantContext tenantContext, IUserContext userContext) : Hub
{
    // Secure by Design: bind SignalR group strictly from server-resolved TenantContext—never from a client parameter.
    public Task JoinTenantGroup()
    {
        if (tenantContext.TenantId.IsEmpty || !userContext.IsAuthenticated || userContext.MustChangePassword)
        {
            throw new HubException("Authenticated tenant context is required.");
        }

        return Groups.AddToGroupAsync(Context.ConnectionId, $"tenant:{tenantContext.TenantId}");
    }
}

public partial class Program;
