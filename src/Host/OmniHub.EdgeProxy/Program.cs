using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OmniHub.Platform.Observability;
using Yarp.ReverseProxy.Transforms;

var builder = WebApplication.CreateBuilder(args);

builder.AddOmniHubObservability("OmniHub.EdgeProxy");

builder.Services.AddHttpClient("ControlPlane", (sp, client) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var baseUrl = config["ControlPlane:ApiBaseUrl"] ?? "https://localhost:5001/";
    client.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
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
            ctx.ProxyRequest.Headers.Remove("X-Tenant-Id");
            ctx.ProxyRequest.Headers.Remove("X-Tenant-Slug");
            ctx.ProxyRequest.Headers.Remove("X-OmniHub-Edge-Sig");
            ctx.ProxyRequest.Headers.Remove("X-OmniHub-Edge-Timestamp");
            ctx.ProxyRequest.Headers.Remove("X-OmniHub-Worker-Key");
            ctx.ProxyRequest.Headers.Remove("X-OmniHub-Admin-Key");

            if (ctx.HttpContext.Items.TryGetValue(BffSessionKeys.SessionItemKey, out var obj) &&
                obj is BffSessionPayload session)
            {
                var config = ctx.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
                var signingKey = config["Security:EdgeSigningKey"];
                if (!string.IsNullOrWhiteSpace(signingKey))
                {
                    var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var payload = $"{session.TenantId:D}:{session.Slug}:{ts}";
                    var sig = Convert.ToHexStringLower(
                        HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes(payload)));

                    ctx.ProxyRequest.Headers.TryAddWithoutValidation("X-Tenant-Id", session.TenantId.ToString("D"));
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation("X-Tenant-Slug", session.Slug);
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation("X-OmniHub-Edge-Timestamp", ts.ToString(CultureInfo.InvariantCulture));
                    ctx.ProxyRequest.Headers.TryAddWithoutValidation("X-OmniHub-Edge-Sig", sig);
                }
            }

            return ValueTask.CompletedTask;
        });
    });

var app = builder.Build();

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

// Fail-closed BFF session & subdomain membership enforcement for all proxied /api/* and /hubs/* traffic.
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    var isProtectedProxyRoute =
        path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase);

    if (!isProtectedProxyRoute)
    {
        await next();
        return;
    }

    var hostSlug = BffHelpers.ExtractSubdomainSlug(context.Request.Host.Host);
    if (string.IsNullOrWhiteSpace(hostSlug))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await Results.Problem(title: "Valid tenant subdomain is required.", statusCode: StatusCodes.Status400BadRequest).ExecuteAsync(context);
        return;
    }

    var config = context.RequestServices.GetRequiredService<IConfiguration>();
    var cookieSigningKey = config["Security:SessionSigningKey"] ?? config["Security:EdgeSigningKey"];
    var rawCookie = context.Request.Cookies[BffSessionKeys.CookieName];

    if (!BffHelpers.TryParseSignedSession(rawCookie, cookieSigningKey, out var session))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await Results.Problem(title: "Authentication required.", statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
        return;
    }

    // Never trust Host header alone: verify session membership matches the requested tenant subdomain.
    if (!string.Equals(session.Slug, hostSlug, StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await Results.Problem(title: "Active session does not belong to this tenant workspace.", statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
        return;
    }

    context.Items[BffSessionKeys.SessionItemKey] = session;
    await next();
});

app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", service = "OmniHub.EdgeProxy" }));

// BFF session endpoints (HttpOnly, Secure, SameSite=Lax cookie scoped to tenant subdomain origin).
app.MapPost("/bff/login", async (
    BffLoginRequest req,
    HttpContext httpContext,
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    IHostEnvironment env,
    CancellationToken ct) =>
{
    var slug = BffHelpers.ExtractSubdomainSlug(httpContext.Request.Host.Host)
               ?? req.TenantSlug?.Trim().ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(slug) || BffHelpers.IsReservedSubdomain(slug))
    {
        return Results.BadRequest(new { error = "A valid tenant subdomain is required." });
    }

    if (string.IsNullOrWhiteSpace(req.Email))
    {
        return Results.BadRequest(new { error = "Email is required." });
    }

    var adminKey = config["Security:ControlPlaneAdminKey"];
    var signingKey = config["Security:SessionSigningKey"] ?? config["Security:EdgeSigningKey"];
    if (string.IsNullOrWhiteSpace(adminKey) || string.IsNullOrWhiteSpace(signingKey))
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    var client = httpClientFactory.CreateClient("ControlPlane");
    using var lookupReq = new HttpRequestMessage(HttpMethod.Get, $"/api/tenants/by-slug/{Uri.EscapeDataString(slug)}");
    lookupReq.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", adminKey);

    using var lookupResp = await client.SendAsync(lookupReq, ct).ConfigureAwait(false);
    if (!lookupResp.IsSuccessStatusCode)
    {
        return Results.Unauthorized();
    }

    var tenant = await lookupResp.Content.ReadFromJsonAsync<ControlPlaneTenantResponse>(ct).ConfigureAwait(false);
    if (tenant is null || tenant.TenantId.Value == Guid.Empty)
    {
        return Results.Unauthorized();
    }

    var payload = new BffSessionPayload(
        tenant.TenantId.Value,
        tenant.Slug,
        tenant.CellId,
        req.Email.Trim().ToLowerInvariant(),
        Role: "Operator",
        ExpiresAtUnix: DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds());

    var signedCookie = BffHelpers.SignSession(payload, signingKey);
    httpContext.Response.Cookies.Append(
        BffSessionKeys.CookieName,
        signedCookie,
        new CookieOptions
        {
            HttpOnly = true,
            Secure = !env.IsDevelopment(),
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = DateTimeOffset.UtcNow.AddHours(12),
        });

    return Results.Ok(new
    {
        authenticated = true,
        tenantId = payload.TenantId,
        tenantSlug = payload.Slug,
        cellId = payload.CellId,
        role = payload.Role,
    });
});

app.MapPost("/bff/logout", (HttpContext httpContext) =>
{
    httpContext.Response.Cookies.Delete(BffSessionKeys.CookieName, new CookieOptions { Path = "/" });
    return Results.NoContent();
});

app.MapGet("/bff/session", (HttpContext httpContext, IConfiguration config) =>
{
    var signingKey = config["Security:SessionSigningKey"] ?? config["Security:EdgeSigningKey"];
    var rawCookie = httpContext.Request.Cookies[BffSessionKeys.CookieName];

    if (!BffHelpers.TryParseSignedSession(rawCookie, signingKey, out var session))
    {
        return Results.Ok(new { authenticated = false });
    }

    return Results.Ok(new
    {
        authenticated = true,
        tenantId = session.TenantId,
        tenantSlug = session.Slug,
        cellId = session.CellId,
        role = session.Role,
    });
});

app.MapReverseProxy();

app.Run();

internal static class BffSessionKeys
{
    public const string CookieName = "omnihub_session";
    public const string SessionItemKey = "OmniHub.BffSession";
}

internal sealed record BffLoginRequest(string Email, string? Password = null, string? TenantSlug = null);

internal sealed record ControlPlaneTenantId(Guid Value);

internal sealed record ControlPlaneTenantResponse(ControlPlaneTenantId TenantId, string Slug, string Name, string CellId);

internal sealed record BffSessionPayload(
    Guid TenantId,
    string Slug,
    string CellId,
    string Email,
    string Role,
    long ExpiresAtUnix);

internal static class BffHelpers
{
    private static readonly HashSet<string> ReservedSubdomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "api", "webhooks", "admin", "status", "www", "auth", "cdn", "localhost",
    };

    public static bool IsReservedSubdomain(string slug) => ReservedSubdomains.Contains(slug);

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

    public static string SignSession(BffSessionPayload payload, string key)
    {
        var json = JsonSerializer.Serialize(payload);
        var dataB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        var sig = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(dataB64)));
        return $"{dataB64}.{sig}";
    }

    public static bool TryParseSignedSession(string? rawCookie, string? key, out BffSessionPayload payload)
    {
        payload = default!;
        if (string.IsNullOrWhiteSpace(rawCookie) || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var dot = rawCookie.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot >= rawCookie.Length - 1)
        {
            return false;
        }

        var dataB64 = rawCookie[..dot];
        var providedSig = rawCookie[(dot + 1)..];
        var expectedSig = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(dataB64)));

        var providedBytes = Encoding.UTF8.GetBytes(providedSig.Trim().ToLowerInvariant());
        var expectedBytes = Encoding.UTF8.GetBytes(expectedSig);
        if (providedBytes.Length != expectedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
        {
            return false;
        }

        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(dataB64));
            var parsed = JsonSerializer.Deserialize<BffSessionPayload>(json);
            if (parsed is null || parsed.TenantId == Guid.Empty || string.IsNullOrWhiteSpace(parsed.Slug))
            {
                return false;
            }

            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > parsed.ExpiresAtUnix)
            {
                return false;
            }

            payload = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }
}

public partial class Program;
