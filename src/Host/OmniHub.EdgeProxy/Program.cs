using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Observability;
using Yarp.ReverseProxy.Transforms;

var builder = WebApplication.CreateBuilder(args);

builder.AddOmniHubObservability("OmniHub.EdgeProxy");

// Trust forwarded headers strictly from private Docker/LAN/loopback ingress proxies (Caddy).
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Only Caddy sits directly in front of EdgeProxy; Caddy validates Cloudflare trusted_proxies.
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("10.0.0.0"), 8));
    options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("172.16.0.0"), 12));
    options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("192.168.0.0"), 16));
    options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("fc00::"), 7));
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("bff-login", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        });
    });
});

builder.Services.AddHttpClient("ControlPlane", (sp, client) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var baseUrl = config["ControlPlane:ApiBaseUrl"] ?? "https://localhost:5001/";
    client.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services
    .AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddTransforms(transformContext =>
    {
        var routeId = transformContext.Route.RouteId;
        if (string.Equals(routeId, "webhooks-route", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        transformContext.AddRequestTransform(ctx =>
        {
            // Secure by Design: always strip untrusted client-supplied internal headers before proxying.
            foreach (var header in EdgeIdentitySigner.AllInternalHeaders)
            {
                ctx.ProxyRequest.Headers.Remove(header);
            }

            // ADR-007: forward the request's validated correlation ID so causal lineage flows end-to-end.
            var correlationId = BffHelpers.GetOrCreateCorrelationId(ctx.HttpContext);
            ctx.ProxyRequest.Headers.Remove(EdgeIdentitySigner.CorrelationIdHeader);
            ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.CorrelationIdHeader, correlationId);

            if (ctx.HttpContext.Items.TryGetValue(BffSessionKeys.SessionItemKey, out var obj) &&
                obj is ControlPlaneValidatedSession session)
            {
                var config = ctx.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
                var signingKey = config["Security:EdgeSigningKey"];
                if (!string.IsNullOrWhiteSpace(signingKey))
                {
                    var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var permsCsv = EdgeIdentitySigner.BuildCanonicalPermissions(session.Permissions);
                    const string actorType = ActorTypes.Human;
                    var sig = EdgeIdentitySigner.ComputeSignature(
                        signingKey,
                        session.TenantId.Value,
                        session.TenantSlug,
                        session.UserId,
                        session.IsPlatformAdmin,
                        session.MustChangePassword,
                        permsCsv,
                        ts,
                        actorType);

                    ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.TenantIdHeader, session.TenantId.Value.ToString("D"));
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.TenantSlugHeader, session.TenantSlug);
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.UserIdHeader, session.UserId.ToString("D"));
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.UserPermissionsHeader, permsCsv);
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.PlatformAdminHeader, session.IsPlatformAdmin ? "1" : "0");
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.MustChangePasswordHeader, session.MustChangePassword ? "1" : "0");
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.ActorTypeHeader, actorType);
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.TimestampHeader, ts.ToString(CultureInfo.InvariantCulture));
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation(EdgeIdentitySigner.SignatureHeader, sig);
                }
            }

            return ValueTask.CompletedTask;
        });
    });

var app = builder.Build();

// Secure by Design (Fail-Fast Startup): never run Production EdgeProxy without strong signing & control-plane keys.
if (!app.Environment.IsDevelopment())
{
    ProductionSecretValidator.ValidateRequired(
        "OmniHub.EdgeProxy",
        ("Security:EdgeSigningKey", app.Configuration["Security:EdgeSigningKey"]),
        ("Security:ControlPlaneAdminKey", app.Configuration["Security:ControlPlaneAdminKey"]));
}

app.UseForwardedHeaders();
app.UseRateLimiter();

app.Use(async (context, next) =>
{
    var correlationId = BffHelpers.GetOrCreateCorrelationId(context);
    // Use OnStarting so YARP response-header copies from upstream OmniHub.Api never produce duplicate headers.
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers[EdgeIdentitySigner.CorrelationIdHeader] = correlationId;
        return Task.CompletedTask;
    });
    await next();
});

// CSRF defense for sibling subdomains (SameSite=Lax treats *.omnihub.com as same-site):
// Reject any cross-origin mutating request whose Origin/Referer host does not exactly match Request.Host.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var isCookieSurface =
        path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/bff", StringComparison.OrdinalIgnoreCase);

    if (isCookieSurface && BffHelpers.IsStateChangingMethod(context.Request.Method))
    {
        var origin = context.Request.Headers.Origin.FirstOrDefault();
        var referer = context.Request.Headers.Referer.FirstOrDefault();
        var sourceHeader = !string.IsNullOrWhiteSpace(origin) ? origin : referer;

        if (!string.IsNullOrWhiteSpace(sourceHeader) &&
            !BffHelpers.MatchesRequestHost(sourceHeader, context.Request.Host))
        {
            await BffHelpers.WriteProblemAsync(
                context,
                StatusCodes.Status403Forbidden,
                "Cross-origin state-changing request rejected.",
                OmniHubErrorCodes.Forbidden,
                retryable: false).ConfigureAwait(false);
            return;
        }
    }

    await next();
});

// Fail-closed server-backed BFF session, subdomain membership, and must-change-password enforcement.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var isProtectedProxyRoute =
        path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase);

    if (!isProtectedProxyRoute)
    {
        await next();
        return;
    }

    var hostSlug = BffHelpers.ExtractSubdomainSlug(context.Request.Host.Host);
    if (string.IsNullOrWhiteSpace(hostSlug))
    {
        await BffHelpers.WriteProblemAsync(
            context,
            StatusCodes.Status400BadRequest,
            "Valid tenant subdomain is required.",
            OmniHubErrorCodes.ValidationFailed,
            retryable: false).ConfigureAwait(false);
        return;
    }

    var rawCookie = context.Request.Cookies[BffSessionKeys.CookieName];
    if (string.IsNullOrWhiteSpace(rawCookie))
    {
        await BffHelpers.WriteProblemAsync(
            context,
            StatusCodes.Status401Unauthorized,
            "Authentication required.",
            OmniHubErrorCodes.AuthRequired,
            retryable: false).ConfigureAwait(false);
        return;
    }

    var config = context.RequestServices.GetRequiredService<IConfiguration>();
    var httpClientFactory = context.RequestServices.GetRequiredService<IHttpClientFactory>();
    var correlationId = BffHelpers.GetOrCreateCorrelationId(context);

    var (status, session) = await BffHelpers.ValidateSessionAsync(
        httpClientFactory, config, rawCookie, hostSlug, correlationId, context.RequestAborted).ConfigureAwait(false);

    if (status == SessionValidationResult.WrongTenant)
    {
        await BffHelpers.WriteProblemAsync(
            context,
            StatusCodes.Status403Forbidden,
            "Active session does not belong to this tenant workspace.",
            OmniHubErrorCodes.Forbidden,
            retryable: false).ConfigureAwait(false);
        return;
    }

    if (status != SessionValidationResult.Valid || session is null)
    {
        await BffHelpers.WriteProblemAsync(
            context,
            StatusCodes.Status401Unauthorized,
            "Authentication required.",
            OmniHubErrorCodes.AuthRequired,
            retryable: false).ConfigureAwait(false);
        return;
    }

    if (session.MustChangePassword)
    {
        await BffHelpers.WriteProblemAsync(
            context,
            StatusCodes.Status403Forbidden,
            "Password change required before accessing workspace.",
            OmniHubErrorCodes.PasswordChangeRequired,
            retryable: false,
            suggestedAction: "change_password",
            type: "urn:omnihub:password-change-required").ConfigureAwait(false);
        return;
    }

    context.Items[BffSessionKeys.SessionItemKey] = session;
    await next();
});

app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", service = "OmniHub.EdgeProxy" }));

// BFF login: authenticates email + password + tenant membership against ControlPlane and issues an opaque HttpOnly cookie.
app.MapPost("/bff/login", async (
    BffLoginRequest req,
    HttpContext httpContext,
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    IHostEnvironment env,
    CancellationToken ct) =>
{
    var hostSlug = BffHelpers.ExtractSubdomainSlug(httpContext.Request.Host.Host);
    var slug = hostSlug ?? (env.IsDevelopment() ? req.TenantSlug?.Trim().ToLowerInvariant() : null);
    if (string.IsNullOrWhiteSpace(slug) || BffHelpers.IsReservedSubdomain(slug))
    {
        return Results.BadRequest(new { error = "A valid tenant subdomain is required." });
    }

    if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrEmpty(req.Password))
    {
        return Results.Unauthorized();
    }

    var adminKey = config["Security:ControlPlaneAdminKey"];
    if (string.IsNullOrWhiteSpace(adminKey))
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    var client = httpClientFactory.CreateClient("ControlPlane");
    using var authReq = new HttpRequestMessage(HttpMethod.Post, "/internal/auth/authenticate")
    {
        Content = JsonContent.Create(new
        {
            tenantSlug = slug,
            email = req.Email.Trim(),
            password = req.Password,
            clientIp = httpContext.Connection.RemoteIpAddress?.ToString(),
        }),
    };
    authReq.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", adminKey);
    authReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.CorrelationIdHeader, BffHelpers.GetOrCreateCorrelationId(httpContext));

    using var authResp = await client.SendAsync(authReq, ct).ConfigureAwait(false);
    if (authResp.StatusCode == HttpStatusCode.Locked)
    {
        return Results.Json(
            new { error = "Account temporarily locked due to too many failed attempts." },
            statusCode: StatusCodes.Status423Locked);
    }

    if (!authResp.IsSuccessStatusCode)
    {
        return Results.Unauthorized();
    }

    var session = await authResp.Content.ReadFromJsonAsync<ControlPlaneAuthenticatedSession>(ct).ConfigureAwait(false);
    if (session is null || string.IsNullOrWhiteSpace(session.SessionToken))
    {
        return Results.Unauthorized();
    }

    // Store slug alongside opaque token in cookie format "{slug}.{token}" so wrong-subdomain attempts return 403 cleanly.
    var cookieValue = $"{session.TenantSlug}.{session.SessionToken}";
    httpContext.Response.Cookies.Append(
        BffSessionKeys.CookieName,
        cookieValue,
        new CookieOptions
        {
            HttpOnly = true,
            Secure = !env.IsDevelopment(),
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = session.ExpiresAt,
        });

    return Results.Ok(new
    {
        authenticated = true,
        userId = session.UserId,
        email = session.Email,
        displayName = session.DisplayName,
        tenantId = session.TenantId.Value,
        tenantSlug = session.TenantSlug,
        role = session.Role,
        permissions = session.Permissions,
        isPlatformAdmin = session.IsPlatformAdmin,
        mustChangePassword = session.MustChangePassword,
    });
}).RequireRateLimiting("bff-login");

app.MapPost("/bff/logout", async (
    HttpContext httpContext,
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    CancellationToken ct) =>
{
    var rawCookie = httpContext.Request.Cookies[BffSessionKeys.CookieName];
    if (BffHelpers.TrySplitCookie(rawCookie, out _, out var rawToken))
    {
        var adminKey = config["Security:ControlPlaneAdminKey"];
        if (!string.IsNullOrWhiteSpace(adminKey))
        {
            var client = httpClientFactory.CreateClient("ControlPlane");
            using var revokeReq = new HttpRequestMessage(HttpMethod.Post, "/internal/auth/revoke-session")
            {
                Content = JsonContent.Create(new { sessionToken = rawToken }),
            };
            revokeReq.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", adminKey);
            revokeReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.CorrelationIdHeader, BffHelpers.GetOrCreateCorrelationId(httpContext));
            using var _ = await client.SendAsync(revokeReq, ct).ConfigureAwait(false);
        }
    }

    httpContext.Response.Cookies.Delete(BffSessionKeys.CookieName, new CookieOptions { Path = "/" });
    return Results.NoContent();
});

app.MapPost("/bff/change-password", async (
    BffChangePasswordRequest req,
    HttpContext httpContext,
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    CancellationToken ct) =>
{
    var hostSlug = BffHelpers.ExtractSubdomainSlug(httpContext.Request.Host.Host);
    var rawCookie = httpContext.Request.Cookies[BffSessionKeys.CookieName];
    if (string.IsNullOrWhiteSpace(hostSlug) || string.IsNullOrWhiteSpace(rawCookie))
    {
        return Results.Unauthorized();
    }

    var correlationId = BffHelpers.GetOrCreateCorrelationId(httpContext);
    var (status, session) = await BffHelpers.ValidateSessionAsync(
        httpClientFactory, config, rawCookie, hostSlug, correlationId, ct).ConfigureAwait(false);

    if (status != SessionValidationResult.Valid || session is null)
    {
        return Results.Unauthorized();
    }

    var adminKey = config["Security:ControlPlaneAdminKey"];
    if (string.IsNullOrWhiteSpace(adminKey))
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    var client = httpClientFactory.CreateClient("ControlPlane");
    using var changeReq = new HttpRequestMessage(HttpMethod.Post, "/internal/auth/change-password")
    {
        Content = JsonContent.Create(new
        {
            userId = session.UserId,
            currentPassword = req.CurrentPassword,
            newPassword = req.NewPassword,
            keepSessionId = session.SessionId,
        }),
    };
    changeReq.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", adminKey);
    changeReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.CorrelationIdHeader, correlationId);

    using var resp = await client.SendAsync(changeReq, ct).ConfigureAwait(false);
    if (resp.StatusCode == HttpStatusCode.BadRequest)
    {
        return Results.BadRequest(new { error = "New password does not meet requirements (min 10 characters)." });
    }

    return resp.IsSuccessStatusCode ? Results.NoContent() : Results.Unauthorized();
});

async Task<IResult> HandleSessionInfoAsync(
    HttpContext httpContext,
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    CancellationToken ct)
{
    var hostSlug = BffHelpers.ExtractSubdomainSlug(httpContext.Request.Host.Host);
    var rawCookie = httpContext.Request.Cookies[BffSessionKeys.CookieName];
    if (string.IsNullOrWhiteSpace(hostSlug) || string.IsNullOrWhiteSpace(rawCookie))
    {
        return Results.Ok(new { authenticated = false });
    }

    var (status, session) = await BffHelpers.ValidateSessionAsync(
        httpClientFactory, config, rawCookie, hostSlug, BffHelpers.GetOrCreateCorrelationId(httpContext), ct).ConfigureAwait(false);

    if (status != SessionValidationResult.Valid || session is null)
    {
        return Results.Ok(new { authenticated = false });
    }

    return Results.Ok(new
    {
        authenticated = true,
        userId = session.UserId,
        email = session.Email,
        displayName = session.DisplayName,
        tenantId = session.TenantId.Value,
        tenantSlug = session.TenantSlug,
        role = session.Role,
        permissions = session.Permissions,
        isPlatformAdmin = session.IsPlatformAdmin,
        mustChangePassword = session.MustChangePassword,
    });
}

app.MapGet("/bff/me", HandleSessionInfoAsync);
app.MapGet("/bff/session", HandleSessionInfoAsync);

app.MapReverseProxy();

app.Run();

internal static class BffSessionKeys
{
    public const string CookieName = "omnihub_session";
    public const string SessionItemKey = "OmniHub.BffSession";
    public const string CorrelationIdItemKey = "OmniHub.CorrelationId";
}

internal enum SessionValidationResult
{
    Invalid,
    WrongTenant,
    Valid,
}

internal sealed record BffLoginRequest(string Email, string Password, string? TenantSlug = null);
internal sealed record BffChangePasswordRequest(string CurrentPassword, string NewPassword);
internal sealed record ControlPlaneTenantId(Guid Value);

internal sealed record ControlPlaneAuthenticatedSession(
    Guid SessionId,
    string SessionToken,
    Guid UserId,
    string Email,
    string DisplayName,
    ControlPlaneTenantId TenantId,
    string TenantSlug,
    string Role,
    IReadOnlyList<string> Permissions,
    bool IsPlatformAdmin,
    bool MustChangePassword,
    DateTimeOffset ExpiresAt);

internal sealed record ControlPlaneValidatedSession(
    Guid SessionId,
    Guid UserId,
    string Email,
    string DisplayName,
    ControlPlaneTenantId TenantId,
    string TenantSlug,
    string Role,
    IReadOnlyList<string> Permissions,
    bool IsPlatformAdmin,
    bool MustChangePassword,
    DateTimeOffset ExpiresAt);

internal static class BffHelpers
{
    private static readonly HashSet<string> ReservedSubdomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "api", "webhooks", "admin", "status", "www", "auth", "cdn", "localhost",
    };

    public static bool IsReservedSubdomain(string slug) => ReservedSubdomains.Contains(slug);

    public static bool IsStateChangingMethod(string method) =>
        HttpMethods.IsPost(method) ||
        HttpMethods.IsPut(method) ||
        HttpMethods.IsPatch(method) ||
        HttpMethods.IsDelete(method);

    public static bool MatchesRequestHost(string originOrReferer, HostString requestHost)
    {
        if (!Uri.TryCreate(originOrReferer, UriKind.Absolute, out var sourceUri))
        {
            return false;
        }

        if (!string.Equals(sourceUri.Host, requestHost.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (requestHost.Port.HasValue && sourceUri.Port != requestHost.Port.Value)
        {
            return false;
        }

        return true;
    }

    public static string? ExtractSubdomainSlug(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        var first = parts[0].Trim().ToLowerInvariant();
        return ReservedSubdomains.Contains(first) ? null : first;
    }

    public static bool TrySplitCookie(string? rawCookie, out string cookieSlug, out string rawToken)
    {
        cookieSlug = string.Empty;
        rawToken = string.Empty;
        if (string.IsNullOrWhiteSpace(rawCookie))
        {
            return false;
        }

        var dot = rawCookie.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot >= rawCookie.Length - 1)
        {
            return false;
        }

        cookieSlug = rawCookie[..dot].Trim().ToLowerInvariant();
        rawToken = rawCookie[(dot + 1)..].Trim();
        return !string.IsNullOrWhiteSpace(cookieSlug) && !string.IsNullOrWhiteSpace(rawToken);
    }

    public static string GetOrCreateCorrelationId(HttpContext context)
    {
        if (context.Items.TryGetValue(BffSessionKeys.CorrelationIdItemKey, out var existing) &&
            existing is string cached &&
            !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var incoming = DiagnosticSanitizer.SanitizeCorrelationId(
            context.Request.Headers[EdgeIdentitySigner.CorrelationIdHeader].FirstOrDefault());
        var resolved = incoming ?? OperationContextExtensions.ResolveActiveTraceId() ?? Guid.CreateVersion7().ToString("N");
        context.Items[BffSessionKeys.CorrelationIdItemKey] = resolved;
        return resolved;
    }

    public static Task WriteProblemAsync(
        HttpContext context,
        int statusCode,
        string title,
        string errorCode,
        bool retryable,
        string? suggestedAction = null,
        string? type = null)
    {
        var correlationId = GetOrCreateCorrelationId(context);
        context.Response.Headers[EdgeIdentitySigner.CorrelationIdHeader] = correlationId;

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
            type: type,
            extensions: extensions).ExecuteAsync(context);
    }

    public static async Task<(SessionValidationResult Status, ControlPlaneValidatedSession? Session)> ValidateSessionAsync(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string rawCookie,
        string hostSlug,
        string correlationId,
        CancellationToken ct)
    {
        if (!TrySplitCookie(rawCookie, out var cookieSlug, out var rawToken))
        {
            return (SessionValidationResult.Invalid, null);
        }

        // Fast fail-closed subdomain mismatch check before even calling ControlPlane.
        if (!string.Equals(cookieSlug, hostSlug, StringComparison.OrdinalIgnoreCase))
        {
            return (SessionValidationResult.WrongTenant, null);
        }

        var adminKey = config["Security:ControlPlaneAdminKey"];
        if (string.IsNullOrWhiteSpace(adminKey))
        {
            return (SessionValidationResult.Invalid, null);
        }

        var client = httpClientFactory.CreateClient("ControlPlane");
        using var req = new HttpRequestMessage(HttpMethod.Post, "/internal/auth/validate-session")
        {
            Content = JsonContent.Create(new { sessionToken = rawToken, tenantSlug = hostSlug }),
        };
        req.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", adminKey);
        req.Headers.TryAddWithoutValidation(EdgeIdentitySigner.CorrelationIdHeader, correlationId);

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return (SessionValidationResult.Invalid, null);
        }

        var session = await resp.Content.ReadFromJsonAsync<ControlPlaneValidatedSession>(ct).ConfigureAwait(false);
        if (session is null || session.TenantId.Value == Guid.Empty)
        {
            return (SessionValidationResult.Invalid, null);
        }

        return (SessionValidationResult.Valid, session);
    }
}

public partial class Program;
