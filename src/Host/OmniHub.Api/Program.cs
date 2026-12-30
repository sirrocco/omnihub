using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using Microsoft.OpenApi;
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
builder.Services.AddScoped<IOperationContext>(sp => sp.GetRequiredService<HttpIdentityContext>());
builder.Services.AddSingleton(new ActivitySource("OmniHub.Api"));
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = ctx =>
    {
        var opContext = ctx.HttpContext.RequestServices.GetService<IOperationContext>();
        var status = ctx.ProblemDetails.Status ?? ctx.HttpContext.Response.StatusCode;
        ctx.ProblemDetails.Extensions.TryAdd("code", MapDefaultErrorCode(status));
        ctx.ProblemDetails.Extensions.TryAdd("retryable", status >= 500 || status == StatusCodes.Status429TooManyRequests);
        ctx.ProblemDetails.Extensions.TryAdd("correlationId", opContext?.CorrelationId ?? ctx.HttpContext.TraceIdentifier);
    };
});
builder.Services.AddSignalR();
builder.Services.AddOpenApi(options =>
{
    options.AddOperationTransformer((operation, context, _) =>
    {
        var metadata = context.Description.ActionDescriptor.EndpointMetadata;
        var riskMeta = metadata.OfType<OperationRiskMetadata>().LastOrDefault();
        var permMeta = metadata.OfType<RequiredPermissionMetadata>().LastOrDefault();

        if (riskMeta is not null || permMeta is not null)
        {
            operation.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
            if (riskMeta is not null)
            {
                operation.Extensions["x-omnihub-risk-tier"] = new JsonNodeExtension(JsonValue.Create(riskMeta.Tier.ToString())!);
                operation.Extensions["x-omnihub-idempotency-mode"] = new JsonNodeExtension(JsonValue.Create(riskMeta.IdempotencyMode.ToString())!);
                operation.Extensions["x-omnihub-idempotent"] = new JsonNodeExtension(JsonValue.Create(riskMeta.IsIdempotent)!);
            }

            if (permMeta is not null)
            {
                operation.Extensions["x-omnihub-permission"] = new JsonNodeExtension(
                    JsonValue.Create(permMeta.Permission ?? "any-tenant-member")!);
            }
        }

        return Task.CompletedTask;
    });
});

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

var migrateOnly = args.Any(a => string.Equals(a, "--migrate-only", StringComparison.OrdinalIgnoreCase));
if (migrateOnly)
{
    var migrator = app.Services.GetRequiredService<IDatabaseMigrator>();
    await migrator.MigrateControlPlaneAsync();
    await migrator.MigrateAllCellsAsync();
    return;
}

// Secure by Design (Fail-Fast Startup): never run Production API without strong internal signing & service keys.
if (!app.Environment.IsDevelopment())
{
    ProductionSecretValidator.ValidateRequired(
        "OmniHub.Api",
        ("Security:EdgeSigningKey", app.Configuration["Security:EdgeSigningKey"]),
        ("Security:ControlPlaneAdminKey", app.Configuration["Security:ControlPlaneAdminKey"]),
        ("Security:WorkerApiKey", app.Configuration["Security:WorkerApiKey"]));
}

// Baseline HTTP security headers (OWASP ASVS) & ADR-007 correlation propagation.
// Runs before UseExceptionHandler and is also re-applied on exception responses (Response.Clear wipes headers).
app.Use(async (context, next) =>
{
    ApplyBaselineHeaders(context);

    var opContext = context.RequestServices.GetRequiredService<IOperationContext>();
    Activity.Current?.SetTag("omnihub.correlation_id", opContext.CorrelationId);

    await next();
});

// Secure by Design & ADR-007: never leak stack traces, SQL constraints, or internal details;
// always attach stable machine-actionable code, retryable flag, correlationId, and security headers.
app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var (statusCode, title, errorCode, retryable, suggestedAction) = exception switch
        {
            DomainOperationException dom => (dom.SuggestedHttpStatus, dom.Message, dom.ErrorCode, dom.Retryable, dom.SuggestedAction),
            BadHttpRequestException => (StatusCodes.Status400BadRequest, "Malformed request payload.", OmniHubErrorCodes.ValidationFailed, false, (string?)null),
            UnauthorizedAccessException => (StatusCodes.Status403Forbidden, "Access denied.", OmniHubErrorCodes.Forbidden, false, (string?)null),
            ArgumentException => (StatusCodes.Status400BadRequest, "Invalid request parameters.", OmniHubErrorCodes.ValidationFailed, false, (string?)null),
            InvalidOperationException => (StatusCodes.Status409Conflict, "Operation could not be completed.", OmniHubErrorCodes.Conflict, false, (string?)null),
            _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred.", OmniHubErrorCodes.InternalError, true, (string?)null),
        };

        await WriteProblemAsync(context, statusCode, title, errorCode, retryable, suggestedAction).ConfigureAwait(false);
    });
});

// Fail-closed security, RBAC, and ADR-007 OperationRiskMetadata enforcement:
// 1. /internal/worker/* requires a valid X-OmniHub-Worker-Key (constant-time comparison).
// 2. /internal/auth/* requires X-OmniHub-Admin-Key ONLY (never browser sessions).
// 3. /api/tenants/* requires X-OmniHub-Admin-Key OR an authenticated Platform Admin session + OperationRiskMetadata.
// 4. All other /api/* and /hubs/* routes require a verified TenantId + UserContext (HMAC-signed by EdgeProxy)
//    and enforce must-change-password + fail-closed RequiredPermissionMetadata + OperationRiskMetadata.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var config = context.RequestServices.GetRequiredService<IConfiguration>();
    var env = context.RequestServices.GetRequiredService<IHostEnvironment>();

    if (path.StartsWithSegments("/internal/worker", StringComparison.OrdinalIgnoreCase))
    {
        var expectedWorkerKey = config["Security:WorkerApiKey"];
        var providedWorkerKey = context.Request.Headers["X-OmniHub-Worker-Key"].FirstOrDefault();
        if (!FixedTimeSecretEquals(expectedWorkerKey, providedWorkerKey))
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status401Unauthorized,
                "Worker authentication required.",
                OmniHubErrorCodes.AuthRequired,
                retryable: false).ConfigureAwait(false);
            return;
        }

        context.Items[HttpIdentityContext.WorkerAuthenticatedItemKey] = true;
        Activity.Current?.SetTag("omnihub.actor_type", ActorTypes.Worker);
        await next();
        return;
    }

    if (path.StartsWithSegments("/internal/auth", StringComparison.OrdinalIgnoreCase))
    {
        var expectedAdminKey = config["Security:ControlPlaneAdminKey"];
        var providedAdminKey = context.Request.Headers["X-OmniHub-Admin-Key"].FirstOrDefault();
        if (!FixedTimeSecretEquals(expectedAdminKey, providedAdminKey))
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status401Unauthorized,
                "Internal BFF authentication required.",
                OmniHubErrorCodes.AuthRequired,
                retryable: false).ConfigureAwait(false);
            return;
        }

        await next();
        return;
    }

    if (path.StartsWithSegments("/api/tenants", StringComparison.OrdinalIgnoreCase))
    {
        var allowDevOpenSlugLookup = env.IsDevelopment()
                                     && config.GetValue("Security:AllowUnsignedTenantHeader", false)
                                     && HttpMethods.IsGet(context.Request.Method)
                                     && path.StartsWithSegments("/api/tenants/by-slug", StringComparison.OrdinalIgnoreCase);

        if (!allowDevOpenSlugLookup)
        {
            var expectedAdminKey = config["Security:ControlPlaneAdminKey"];
            var providedAdminKey = context.Request.Headers["X-OmniHub-Admin-Key"].FirstOrDefault();
            var isValidAdminKey = FixedTimeSecretEquals(expectedAdminKey, providedAdminKey);

            var userContext = context.RequestServices.GetRequiredService<IUserContext>();
            var isPlatformAdminSession = userContext.IsAuthenticated && userContext.IsPlatformAdmin && !userContext.MustChangePassword;

            if (!isValidAdminKey && !isPlatformAdminSession)
            {
                await WriteProblemAsync(
                    context,
                    StatusCodes.Status401Unauthorized,
                    "Control plane authorization required.",
                    OmniHubErrorCodes.AuthRequired,
                    retryable: false).ConfigureAwait(false);
                return;
            }
        }

        var tenantEndpoint = context.GetEndpoint();
        if (tenantEndpoint is not null && tenantEndpoint.Metadata.GetMetadata<OperationRiskMetadata>() is null)
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status403Forbidden,
                "Endpoint risk classification is missing.",
                OmniHubErrorCodes.UnclassifiedEndpoint,
                retryable: false).ConfigureAwait(false);
            return;
        }

        await next();
        return;
    }

    var isApiRoute = path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase);
    var isHubRoute = path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase);
    if (isApiRoute || isHubRoute)
    {
        var tenantContext = context.RequestServices.GetRequiredService<ITenantContext>();
        if (tenantContext.TenantId.IsEmpty)
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status401Unauthorized,
                "Authenticated tenant context is required.",
                OmniHubErrorCodes.AuthRequired,
                retryable: false).ConfigureAwait(false);
            return;
        }

        var userContext = context.RequestServices.GetRequiredService<IUserContext>();
        if (userContext.MustChangePassword)
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status403Forbidden,
                "Password change required before accessing workspace.",
                OmniHubErrorCodes.PasswordChangeRequired,
                retryable: false,
                suggestedAction: "change_password").ConfigureAwait(false);
            return;
        }

        var opContext = context.RequestServices.GetRequiredService<IOperationContext>();
        Activity.Current?.SetTag("omnihub.actor_type", opContext.Actor.TypeToken);

        if (isApiRoute)
        {
            // Fail-closed endpoint metadata RBAC & ADR-007 risk classification:
            // every /api/* endpoint must explicitly declare BOTH RequiredPermissionMetadata and OperationRiskMetadata.
            var endpoint = context.GetEndpoint();
            if (endpoint is not null)
            {
                var permMeta = endpoint.Metadata.GetMetadata<RequiredPermissionMetadata>();
                if (permMeta is null ||
                    (permMeta.Permission is not null && !userContext.HasPermission(permMeta.Permission)))
                {
                    await WriteProblemAsync(
                        context,
                        StatusCodes.Status403Forbidden,
                        "Insufficient permissions for this operation.",
                        OmniHubErrorCodes.Forbidden,
                        retryable: false).ConfigureAwait(false);
                    return;
                }

                var riskMeta = endpoint.Metadata.GetMetadata<OperationRiskMetadata>();
                if (riskMeta is null)
                {
                    await WriteProblemAsync(
                        context,
                        StatusCodes.Status403Forbidden,
                        "Endpoint risk classification is missing.",
                        OmniHubErrorCodes.UnclassifiedEndpoint,
                        retryable: false).ConfigureAwait(false);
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
app.MapDiagnosticEndpoints();
app.MapInternalWorkerEndpoints();
app.MapHub<OperationsHub>("/hubs/operations");

app.Run();

static void ApplyBaselineHeaders(HttpContext context)
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";

    var opContext = context.RequestServices.GetService<IOperationContext>();
    context.Response.Headers[EdgeIdentitySigner.CorrelationIdHeader] =
        opContext?.CorrelationId ?? context.TraceIdentifier;
}

static string MapDefaultErrorCode(int statusCode) => statusCode switch
{
    StatusCodes.Status400BadRequest => OmniHubErrorCodes.ValidationFailed,
    StatusCodes.Status401Unauthorized => OmniHubErrorCodes.AuthRequired,
    StatusCodes.Status403Forbidden => OmniHubErrorCodes.Forbidden,
    StatusCodes.Status404NotFound => OmniHubErrorCodes.NotFound,
    StatusCodes.Status409Conflict => OmniHubErrorCodes.Conflict,
    _ => OmniHubErrorCodes.InternalError,
};

static Task WriteProblemAsync(
    HttpContext context,
    int statusCode,
    string title,
    string errorCode,
    bool retryable,
    string? suggestedAction = null)
{
    ApplyBaselineHeaders(context);

    var opContext = context.RequestServices.GetService<IOperationContext>();
    var correlationId = opContext?.CorrelationId ?? context.TraceIdentifier;

    var extensions = new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["code"] = errorCode,
        ["retryable"] = retryable,
        ["correlationId"] = correlationId,
    };

    if (!string.IsNullOrWhiteSpace(suggestedAction))
    {
        extensions["suggestedAction"] = suggestedAction;
    }

    context.Response.StatusCode = statusCode;
    return Results.Problem(
        title: title,
        statusCode: statusCode,
        extensions: extensions).ExecuteAsync(context);
}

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
    TimeProvider timeProvider) : ITenantContext, IUserContext, IOperationContext
{
    public const string WorkerAuthenticatedItemKey = "OmniHub.WorkerAuthenticated";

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
    private ActorIdentity _actor = ActorIdentity.System;
    private string? _correlationId;
    private string? _causationId;

    public TenantId TenantId { get { EnsureResolved(); return _tenantId; } }
    public string? TenantSlug { get { EnsureResolved(); return _tenantSlug; } }
    public Guid UserId { get { EnsureResolved(); return _userId; } }
    public bool IsAuthenticated { get { EnsureResolved(); return _isAuthenticated; } }
    public bool IsPlatformAdmin { get { EnsureResolved(); return _isPlatformAdmin; } }
    public bool MustChangePassword { get { EnsureResolved(); return _mustChangePassword; } }
    public IReadOnlySet<string> Permissions { get { EnsureResolved(); return _permissions; } }

    public ActorIdentity Actor
    {
        get
        {
            var httpContext = accessor.HttpContext;
            if (httpContext?.Items.ContainsKey(WorkerAuthenticatedItemKey) == true)
            {
                return ActorIdentity.Worker;
            }

            EnsureResolved();
            return _actor;
        }
    }

    public string CorrelationId
    {
        get
        {
            if (_correlationId is not null)
            {
                return _correlationId;
            }

            var headerValue = accessor.HttpContext?.Request.Headers[EdgeIdentitySigner.CorrelationIdHeader].FirstOrDefault();
            var sanitized = DiagnosticSanitizer.SanitizeCorrelationId(headerValue);
            if (sanitized is not null)
            {
                _correlationId = sanitized;
                return _correlationId;
            }

            _correlationId = OperationContextExtensions.ResolveActiveTraceId() ?? Guid.CreateVersion7().ToString("N");
            return _correlationId;
        }
    }

    public string? CausationId
    {
        get
        {
            if (_causationId is not null)
            {
                return _causationId;
            }

            var httpContext = accessor.HttpContext;
            if (httpContext?.Items.ContainsKey(WorkerAuthenticatedItemKey) == true)
            {
                var headerValue = httpContext.Request.Headers[EdgeIdentitySigner.CausationIdHeader].FirstOrDefault();
                _causationId = DiagnosticSanitizer.SanitizeCorrelationId(headerValue);
            }

            return _causationId;
        }
    }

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

        // Production path: verify full-claim HMAC-SHA256 signature stamped by OmniHub.EdgeProxy (including actor provenance).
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

            var rawActorType = httpContext.Request.Headers[EdgeIdentitySigner.ActorTypeHeader].FirstOrDefault();
            ActorType actorType;
            if (string.IsNullOrWhiteSpace(rawActorType))
            {
                actorType = ActorType.Human;
            }
            else if (!ActorTypes.TryParse(rawActorType, out actorType))
            {
                // Fail closed on unrecognized actor type header.
                return;
            }

            var actorTypeToken = ActorTypes.ToStorageToken(actorType);

            var rawObo = httpContext.Request.Headers[EdgeIdentitySigner.OnBehalfOfUserIdHeader].FirstOrDefault();
            Guid? onBehalfOfUserId = null;
            if (!string.IsNullOrWhiteSpace(rawObo))
            {
                if (!Guid.TryParse(rawObo, out var parsedObo) || parsedObo == Guid.Empty)
                {
                    // Fail closed on malformed delegation header.
                    return;
                }

                onBehalfOfUserId = parsedObo;
            }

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
                    MaxEdgeSignatureSkew,
                    actorTypeToken,
                    onBehalfOfUserId))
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
            _actor = new ActorIdentity(actorType, parsedUserId, onBehalfOfUserId);
            return;
        }

        // Local development opt-in only (never enabled in Production).
        if (environment.IsDevelopment() && configuration.GetValue("Security:AllowUnsignedTenantHeader", false))
        {
            _tenantId = new TenantId(parsedTenantId);
            _tenantSlug = slug;
            _isAuthenticated = true;
            _permissions = AllPermissions;
            _actor = new ActorIdentity(ActorType.Human);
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
